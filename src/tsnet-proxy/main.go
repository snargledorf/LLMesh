package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"net/http"
	"net/http/httputil"
	"net/url"
	"os"
	"os/signal"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"

	"tailscale.com/client/local"
	"tailscale.com/tsnet"
)

type peerInfo struct {
	Hostname       string `json:"hostname"`
	DNSName        string `json:"dnsName"`
	TailscaleIP    string `json:"tailscaleIp"`
	IsOnline       bool   `json:"isOnline"`
	ConnectionType string `json:"connectionType"`
	RelayRegion    string `json:"relayRegion"`
}

type peersResponse struct {
	SelfState       string     `json:"selfState"`
	AuthURL         string     `json:"authUrl"`
	SelfHostname    string     `json:"selfHostname"`
	SelfTailscaleIP string     `json:"selfTailscaleIp"`
	Peers           []peerInfo `json:"peers"`
}

var authURLPattern = regexp.MustCompile(`https://login\.tailscale\.com/\S+`)

func envOrDefault(key, fallback string) string {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		return v
	}
	return fallback
}

func envIntOrDefault(key string, fallback int) int {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		if n, err := strconv.Atoi(v); err == nil {
			return n
		}
	}
	return fallback
}

func defaultStateDir() string {
	cfgDir, err := os.UserConfigDir()
	if err != nil || cfgDir == "" {
		return filepath.Join(".", "tsnet-state")
	}
	return filepath.Join(cfgDir, "llmesh", "tsnet")
}

func main() {
	defaultHost, _ := os.Hostname()
	if defaultHost == "" {
		defaultHost = "llmesh-node"
	}

	hostname := flag.String("hostname", envOrDefault("LLMESH_HOSTNAME", defaultHost), "Tailscale node hostname")
	stateDir := flag.String("state-dir", envOrDefault("LLMESH_STATE_DIR", defaultStateDir()), "Directory for persistent tsnet node state")
	targetPort := flag.Int("target-port", envIntOrDefault("LLMESH_TARGET_PORT", 11436), "Local port for inbound peer requests")
	controlPort := flag.Int("control-port", envIntOrDefault("LLMESH_CONTROL_PORT", 11437), "Local port for control API and forward proxy")
	meshTag := flag.String("mesh-tag", envOrDefault("LLMESH_MESH_TAG", ""), "Optional ACL tag filter for mesh peers (e.g. tag:llmesh)")
	flag.Parse()

	if err := os.MkdirAll(*stateDir, 0o700); err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: failed to create state dir %s: %v\n", *stateDir, err)
		os.Exit(1)
	}

	var authMu sync.RWMutex
	var lastAuthURL string

	srv := &tsnet.Server{
		Hostname: *hostname,
		Dir:      *stateDir,
		Logf:     func(string, ...any) {},
		UserLogf: func(format string, args ...any) {
			msg := fmt.Sprintf(format, args...)
			if u := authURLPattern.FindString(msg); u != "" {
				authMu.Lock()
				lastAuthURL = strings.TrimRight(u, ".,;)")
				authMu.Unlock()
			}
			fmt.Println(msg)
		},
	}

	if err := srv.Start(); err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: failed to start tsnet: %v\n", err)
		os.Exit(1)
	}

	lc, err := srv.LocalClient()
	if err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: failed to get local client: %v\n", err)
		_ = srv.Close()
		os.Exit(1)
	}

	targetURL, err := url.Parse(fmt.Sprintf("http://127.0.0.1:%d", *targetPort))
	if err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: invalid target port: %v\n", err)
		_ = srv.Close()
		os.Exit(1)
	}

	inboundProxy := httputil.NewSingleHostReverseProxy(targetURL)
	inboundProxy.FlushInterval = -1
	inboundProxy.Transport = &http.Transport{DisableCompression: true}

	outboundProxy := &httputil.ReverseProxy{
		FlushInterval: -1,
		Transport: &http.Transport{
			DialContext:        srv.Dial,
			DisableCompression: true,
		},
		Director: func(req *http.Request) {
			req.RequestURI = ""
			if req.URL.Scheme == "" {
				req.URL.Scheme = "http"
			}
			if req.Host == "" {
				req.Host = req.URL.Host
			}
		},
	}

	controlHandler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodConnect {
			handleConnect(w, r, srv)
			return
		}
		if r.URL.IsAbs() {
			outboundProxy.ServeHTTP(w, r)
			return
		}
		if r.Method == http.MethodGet && r.URL.Path == "/peers" {
			handlePeers(w, r, lc, *meshTag, &authMu, &lastAuthURL)
			return
		}
		http.NotFound(w, r)
	})

	controlAddr := fmt.Sprintf("127.0.0.1:%d", *controlPort)
	controlServer := &http.Server{Addr: controlAddr, Handler: controlHandler}

	ln, err := srv.Listen("tcp", fmt.Sprintf(":%d", *targetPort))
	if err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: failed to listen on tsnet port %d: %v\n", *targetPort, err)
		_ = srv.Close()
		os.Exit(1)
	}

	inboundServer := &http.Server{Handler: inboundProxy}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	go func() {
		fmt.Printf("tsnet-proxy: control/proxy listening on http://%s\n", controlAddr)
		if err := controlServer.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			fmt.Fprintf(os.Stderr, "tsnet-proxy: control server error: %v\n", err)
			stop()
		}
	}()

	go func() {
		fmt.Printf("tsnet-proxy: inbound mesh forwarding tsnet:%d -> http://127.0.0.1:%d\n", *targetPort, *targetPort)
		if err := inboundServer.Serve(ln); err != nil && !errors.Is(err, http.ErrServerClosed) {
			fmt.Fprintf(os.Stderr, "tsnet-proxy: inbound server error: %v\n", err)
			stop()
		}
	}()

	<-ctx.Done()
	fmt.Println("tsnet-proxy: shutting down...")

	shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	_ = controlServer.Shutdown(shutdownCtx)
	_ = inboundServer.Shutdown(shutdownCtx)
	_ = ln.Close()
	_ = srv.Close()
}

func handleConnect(w http.ResponseWriter, r *http.Request, srv *tsnet.Server) {
	destConn, err := srv.Dial(r.Context(), "tcp", r.Host)
	if err != nil {
		http.Error(w, fmt.Sprintf("dial %s failed: %v", r.Host, err), http.StatusBadGateway)
		return
	}

	hijacker, ok := w.(http.Hijacker)
	if !ok {
		_ = destConn.Close()
		http.Error(w, "hijacking not supported", http.StatusInternalServerError)
		return
	}

	clientConn, _, err := hijacker.Hijack()
	if err != nil {
		_ = destConn.Close()
		return
	}

	if _, err := clientConn.Write([]byte("HTTP/1.1 200 Connection Established\r\n\r\n")); err != nil {
		_ = clientConn.Close()
		_ = destConn.Close()
		return
	}

	go func() {
		defer destConn.Close()
		defer clientConn.Close()
		_, _ = io.Copy(destConn, clientConn)
	}()

	go func() {
		defer destConn.Close()
		defer clientConn.Close()
		_, _ = io.Copy(clientConn, destConn)
	}()
}

func handlePeers(
	w http.ResponseWriter,
	r *http.Request,
	lc *local.Client,
	meshTag string,
	authMu *sync.RWMutex,
	lastAuthURL *string,
) {
	status, err := lc.Status(r.Context())
	if err != nil {
		http.Error(w, fmt.Sprintf("failed to query tailscale status: %v", err), http.StatusInternalServerError)
		return
	}

	selfState := status.BackendState
	if selfState == "" || selfState == "NoState" {
		selfState = "Starting"
	}

	authURL := status.AuthURL
	if authURL == "" && selfState == "NeedsLogin" {
		authMu.RLock()
		authURL = *lastAuthURL
		authMu.RUnlock()
	}

	resp := peersResponse{
		SelfState: selfState,
		AuthURL:   authURL,
		Peers:     make([]peerInfo, 0),
	}

	if status.Self != nil {
		resp.SelfHostname = status.Self.HostName
		for _, ip := range status.Self.TailscaleIPs {
			if ip.Is4() {
				resp.SelfTailscaleIP = ip.String()
				break
			}
		}
		if resp.SelfTailscaleIP == "" && len(status.Self.TailscaleIPs) > 0 {
			resp.SelfTailscaleIP = status.Self.TailscaleIPs[0].String()
		}
	}

	for _, p := range status.Peer {
		if p == nil || !p.Online {
			continue
		}

		if meshTag != "" {
			matched := false
			if p.Tags != nil {
				for i := 0; i < p.Tags.Len(); i++ {
					if p.Tags.At(i) == meshTag {
						matched = true
						break
					}
				}
			}
			if !matched {
				continue
			}
		} else if status.Self != nil && status.Self.UserID != 0 && p.UserID != 0 && p.UserID != status.Self.UserID {
			continue
		}

		tailscaleIP := ""
		for _, ip := range p.TailscaleIPs {
			if ip.Is4() {
				tailscaleIP = ip.String()
				break
			}
		}
		if tailscaleIP == "" && len(p.TailscaleIPs) > 0 {
			tailscaleIP = p.TailscaleIPs[0].String()
		}

		connType := "relay"
		relayRegion := p.Relay
		if p.CurAddr != "" {
			connType = "direct"
			relayRegion = ""
		}

		resp.Peers = append(resp.Peers, peerInfo{
			Hostname:       p.HostName,
			DNSName:        strings.TrimSuffix(p.DNSName, "."),
			TailscaleIP:    tailscaleIP,
			IsOnline:       p.Online,
			ConnectionType: connType,
			RelayRegion:    relayRegion,
		})
	}

	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(resp)
}
