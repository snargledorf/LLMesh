package main

import (
	"context"
	"crypto/subtle"
	"encoding/base64"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net"
	"net/http"
	"net/http/httputil"
	"net/url"
	"os"
	"os/signal"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"

	"tailscale.com/client/tailscale/apitype"
	"tailscale.com/ipn/ipnstate"
	"tailscale.com/tsnet"
)

const sidecarTokenHeader = "X-LLMesh-Sidecar-Token"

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

type statusProvider interface {
	Status(ctx context.Context) (*ipnstate.Status, error)
}

type controlClient interface {
	statusProvider
	Logout(ctx context.Context) error
	StartLoginInteractive(ctx context.Context) error
}

type inboundClient interface {
	statusProvider
	WhoIs(ctx context.Context, remoteAddr string) (*apitype.WhoIsResponse, error)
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

func constantTimeEqual(a, b string) bool {
	if len(a) != len(b) {
		return false
	}
	return subtle.ConstantTimeCompare([]byte(a), []byte(b)) == 1
}

func isLoopbackHostHeader(hostHeader string, expectedPort int) bool {
	host, port, err := net.SplitHostPort(strings.TrimSpace(hostHeader))
	if err != nil {
		return false
	}
	if port != strconv.Itoa(expectedPort) {
		return false
	}
	lower := strings.ToLower(host)
	return lower == "127.0.0.1" || lower == "localhost" || lower == "::1"
}

func isValidBearerToken(authHeader, expected string) bool {
	if expected == "" {
		return false
	}
	const prefix = "Bearer "
	if len(authHeader) <= len(prefix) || !strings.EqualFold(authHeader[:len(prefix)], prefix) {
		return false
	}
	return constantTimeEqual(strings.TrimSpace(authHeader[len(prefix):]), expected)
}

func isValidProxyAuth(proxyAuthHeader, expected string) bool {
	if expected == "" {
		return false
	}
	if isValidBearerToken(proxyAuthHeader, expected) {
		return true
	}
	const prefix = "Basic "
	if len(proxyAuthHeader) <= len(prefix) || !strings.EqualFold(proxyAuthHeader[:len(prefix)], prefix) {
		return false
	}
	decoded, err := base64.StdEncoding.DecodeString(strings.TrimSpace(proxyAuthHeader[len(prefix):]))
	if err != nil {
		return false
	}
	expectedBasic := "llmesh:" + expected
	return constantTimeEqual(string(decoded), expectedBasic)
}

func peerHasTag(p *ipnstate.PeerStatus, tag string) bool {
	if p == nil || p.Tags == nil {
		return false
	}
	for i := 0; i < p.Tags.Len(); i++ {
		if p.Tags.At(i) == tag {
			return true
		}
	}
	return false
}

func isPeerAuthorized(self *ipnstate.PeerStatus, peer *ipnstate.PeerStatus, meshTag string) bool {
	if peer == nil || !peer.Online {
		return false
	}

	if meshTag != "" {
		return peerHasTag(peer, meshTag)
	}

	// Fail closed when meshTag is unset: require non-zero matching UserID and no ACL tags on either node.
	if self == nil || self.UserID == 0 || peer.UserID == 0 || peer.UserID != self.UserID {
		return false
	}
	if self.Tags != nil && self.Tags.Len() > 0 {
		return false
	}
	if peer.Tags != nil && peer.Tags.Len() > 0 {
		return false
	}
	return true
}

func isInboundCallerAuthorized(status *ipnstate.Status, who *apitype.WhoIsResponse, meshTag string) bool {
	if status == nil || who == nil || who.Node == nil {
		return false
	}

	if meshTag != "" {
		for _, tag := range who.Node.Tags {
			if tag == meshTag {
				return true
			}
		}
		return false
	}

	if status.Self == nil || status.Self.UserID == 0 || who.Node.User == 0 || who.Node.User != status.Self.UserID {
		return false
	}
	if status.Self.Tags != nil && status.Self.Tags.Len() > 0 {
		return false
	}
	if len(who.Node.Tags) > 0 {
		return false
	}
	return true
}

func isOutboundTargetAllowed(targetHostPort string, expectedPort int, status *ipnstate.Status, meshTag string) bool {
	if status == nil {
		return false
	}
	host, port, err := net.SplitHostPort(strings.TrimSpace(targetHostPort))
	if err != nil || port != strconv.Itoa(expectedPort) {
		return false
	}
	normalizedHost := strings.ToLower(strings.TrimSuffix(host, "."))

	for _, p := range status.Peer {
		if !isPeerAuthorized(status.Self, p, meshTag) {
			continue
		}
		dnsName := strings.ToLower(strings.TrimSuffix(p.DNSName, "."))
		if dnsName != "" && normalizedHost == dnsName {
			return true
		}
		for _, ip := range p.TailscaleIPs {
			if strings.EqualFold(normalizedHost, ip.String()) {
				return true
			}
		}
	}
	return false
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
	logoutOnly := flag.Bool("logout", false, "Sign out of Tailscale for the configured state directory and exit")
	flag.Parse()

	controlToken := strings.TrimSpace(os.Getenv("LLMESH_CONTROL_TOKEN"))
	inboundToken := strings.TrimSpace(os.Getenv("LLMESH_INBOUND_TOKEN"))

	if err := os.MkdirAll(*stateDir, 0o700); err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: failed to create state dir %s: %v\n", *stateDir, err)
		os.Exit(1)
	}
	_ = os.Chmod(*stateDir, 0o700)

	if *logoutOnly {
		if err := runOneShotLogout(*hostname, *stateDir); err != nil {
			fmt.Fprintf(os.Stderr, "tsnet-proxy: logout failed: %v\n", err)
			os.Exit(1)
		}
		fmt.Println("tsnet-proxy: signed out of Tailscale.")
		return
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

	inboundProxy := &httputil.ReverseProxy{
		FlushInterval: -1,
		Transport:     &http.Transport{DisableCompression: true},
		Rewrite: func(pr *httputil.ProxyRequest) {
			pr.SetURL(targetURL)
		},
	}

	outboundProxy := &httputil.ReverseProxy{
		FlushInterval: -1,
		Transport: &http.Transport{
			DialContext:        srv.Dial,
			DisableCompression: true,
		},
		Rewrite: func(pr *httputil.ProxyRequest) {
			pr.Out.URL.Scheme = pr.In.URL.Scheme
			if pr.Out.URL.Scheme == "" {
				pr.Out.URL.Scheme = "http"
			}
			pr.Out.URL.Host = pr.In.URL.Host
			pr.Out.Host = pr.In.URL.Host
			pr.Out.RequestURI = ""
			pr.Out.Header.Del("Proxy-Authorization")
		},
	}

	controlHandler := newControlHandler(
		lc,
		outboundProxy,
		*controlPort,
		*targetPort,
		*meshTag,
		controlToken,
		&authMu,
		&lastAuthURL,
	)

	controlAddr := fmt.Sprintf("127.0.0.1:%d", *controlPort)
	controlServer := &http.Server{
		Addr:              controlAddr,
		Handler:           controlHandler,
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       120 * time.Second,
	}

	ln, err := srv.Listen("tcp", fmt.Sprintf(":%d", *targetPort))
	if err != nil {
		fmt.Fprintf(os.Stderr, "tsnet-proxy: failed to listen on tsnet port %d: %v\n", *targetPort, err)
		_ = srv.Close()
		os.Exit(1)
	}

	inboundServer := &http.Server{
		Handler:           newInboundHandler(lc, inboundProxy, targetURL.Host, *meshTag, inboundToken),
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       120 * time.Second,
	}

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

func runOneShotLogout(hostname, stateDir string) error {
	srv := &tsnet.Server{
		Hostname: hostname,
		Dir:      stateDir,
		Logf:     func(string, ...any) {},
	}
	defer func() { _ = srv.Close() }()

	if err := srv.Start(); err != nil {
		return fmt.Errorf("failed to start tsnet: %w", err)
	}

	lc, err := srv.LocalClient()
	if err != nil {
		return fmt.Errorf("failed to get local client: %w", err)
	}

	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()

	return lc.Logout(ctx)
}

func newControlHandler(
	lc controlClient,
	outboundProxy http.Handler,
	controlPort int,
	targetPort int,
	meshTag string,
	controlToken string,
	authMu *sync.RWMutex,
	lastAuthURL *string,
) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodConnect {
			http.Error(w, "CONNECT tunneling is disabled", http.StatusMethodNotAllowed)
			return
		}

		if r.URL.IsAbs() {
			if controlToken != "" && !isValidProxyAuth(r.Header.Get("Proxy-Authorization"), controlToken) {
				w.Header().Set("Proxy-Authenticate", `Basic realm="LLMesh"`)
				http.Error(w, "proxy authentication required", http.StatusProxyAuthRequired)
				return
			}
			if !strings.EqualFold(r.URL.Scheme, "http") {
				http.Error(w, "only http proxy targets are permitted", http.StatusForbidden)
				return
			}

			status, err := lc.Status(r.Context())
			if err != nil {
				http.Error(w, "failed to verify proxy target", http.StatusBadGateway)
				return
			}
			if !isOutboundTargetAllowed(r.URL.Host, targetPort, status, meshTag) {
				http.Error(w, "proxy target is not an authorized mesh peer", http.StatusForbidden)
				return
			}

			r.Header.Del("Proxy-Authorization")
			outboundProxy.ServeHTTP(w, r)
			return
		}

		if !isLoopbackHostHeader(r.Host, controlPort) {
			http.Error(w, "invalid Host header", http.StatusForbidden)
			return
		}

		if r.Method == http.MethodGet && r.URL.Path == "/peers" {
			if controlToken != "" && !isValidBearerToken(r.Header.Get("Authorization"), controlToken) {
				w.Header().Set("WWW-Authenticate", `Bearer realm="LLMesh"`)
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			handlePeers(w, r, lc, meshTag, authMu, lastAuthURL)
			return
		}

		if r.Method == http.MethodPost && r.URL.Path == "/login" {
			if controlToken != "" && !isValidBearerToken(r.Header.Get("Authorization"), controlToken) {
				w.Header().Set("WWW-Authenticate", `Bearer realm="LLMesh"`)
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			if err := lc.StartLoginInteractive(r.Context()); err != nil {
				http.Error(w, fmt.Sprintf("login trigger failed: %v", err), http.StatusInternalServerError)
				return
			}
			w.Header().Set("Content-Type", "application/json")
			_ = json.NewEncoder(w).Encode(map[string]string{"status": "login_started"})
			return
		}

		if r.Method == http.MethodPost && r.URL.Path == "/logout" {
			if controlToken != "" && !isValidBearerToken(r.Header.Get("Authorization"), controlToken) {
				w.Header().Set("WWW-Authenticate", `Bearer realm="LLMesh"`)
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			if err := lc.Logout(r.Context()); err != nil {
				http.Error(w, fmt.Sprintf("logout failed: %v", err), http.StatusInternalServerError)
				return
			}
			authMu.Lock()
			*lastAuthURL = ""
			authMu.Unlock()
			w.Header().Set("Content-Type", "application/json")
			_ = json.NewEncoder(w).Encode(map[string]string{"status": "logged_out"})
			return
		}

		http.NotFound(w, r)
	})
}

func newInboundHandler(
	lc inboundClient,
	inboundProxy http.Handler,
	targetHost string,
	meshTag string,
	inboundToken string,
) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		who, err := lc.WhoIs(r.Context(), r.RemoteAddr)
		if err != nil {
			http.Error(w, "caller identity verification failed", http.StatusForbidden)
			return
		}

		status, err := lc.Status(r.Context())
		if err != nil {
			http.Error(w, "node status unavailable", http.StatusServiceUnavailable)
			return
		}

		if !isInboundCallerAuthorized(status, who, meshTag) {
			http.Error(w, "peer is not authorized for this LLMesh node", http.StatusForbidden)
			return
		}

		r.Host = targetHost
		r.Header.Del(sidecarTokenHeader)
		if inboundToken != "" {
			r.Header.Set(sidecarTokenHeader, inboundToken)
		}

		inboundProxy.ServeHTTP(w, r)
	})
}

func handlePeers(
	w http.ResponseWriter,
	r *http.Request,
	lc statusProvider,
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
		if !isPeerAuthorized(status.Self, p, meshTag) {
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

	sort.Slice(resp.Peers, func(i, j int) bool {
		if resp.Peers[i].DNSName != resp.Peers[j].DNSName {
			return strings.ToLower(resp.Peers[i].DNSName) < strings.ToLower(resp.Peers[j].DNSName)
		}
		return resp.Peers[i].TailscaleIP < resp.Peers[j].TailscaleIP
	})

	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(resp)
}
