package main

import (
	"context"
	"encoding/base64"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"sync"
	"testing"

	"tailscale.com/client/tailscale/apitype"
	"tailscale.com/ipn/ipnstate"
	"tailscale.com/tailcfg"
	"tailscale.com/types/key"
	"tailscale.com/types/views"
)

type fakeInboundClient struct {
	status       *ipnstate.Status
	who          *apitype.WhoIsResponse
	whoErr       error
	logoutCalled bool
	logoutErr    error
	loginCalled  bool
	loginErr     error
}

func (f *fakeInboundClient) Status(context.Context) (*ipnstate.Status, error) {
	return f.status, nil
}

func (f *fakeInboundClient) Logout(context.Context) error {
	f.logoutCalled = true
	return f.logoutErr
}

func (f *fakeInboundClient) StartLoginInteractive(context.Context) error {
	f.loginCalled = true
	return f.loginErr
}

func (f *fakeInboundClient) WhoIs(context.Context, string) (*apitype.WhoIsResponse, error) {
	return f.who, f.whoErr
}

func makeTags(tags ...string) *views.Slice[string] {
	s := views.SliceOf(tags)
	return &s
}

func newTestStatus() *ipnstate.Status {
	ip1 := netip.MustParseAddr("100.64.0.2")
	ip2 := netip.MustParseAddr("100.64.0.3")
	return &ipnstate.Status{
		BackendState: "Running",
		Self: &ipnstate.PeerStatus{
			HostName:     "self-node",
			DNSName:      "self-node.tail.ts.net.",
			UserID:       tailcfg.UserID(100),
			TailscaleIPs: []netip.Addr{netip.MustParseAddr("100.64.0.1")},
		},
		Peer: map[key.NodePublic]*ipnstate.PeerStatus{
			key.NewNode().Public(): {
				HostName:     "gpu-rig",
				DNSName:      "gpu-rig.tail.ts.net.",
				UserID:       tailcfg.UserID(100),
				Online:       true,
				TailscaleIPs: []netip.Addr{ip1},
			},
			key.NewNode().Public(): {
				HostName:     "other-user",
				DNSName:      "other-user.tail.ts.net.",
				UserID:       tailcfg.UserID(200),
				Online:       true,
				TailscaleIPs: []netip.Addr{ip2},
			},
		},
	}
}

func TestIsPeerAuthorized_FailsClosedWithoutMeshTag(t *testing.T) {
	self := &ipnstate.PeerStatus{UserID: tailcfg.UserID(100)}
	sameUser := &ipnstate.PeerStatus{UserID: tailcfg.UserID(100), Online: true}
	zeroUser := &ipnstate.PeerStatus{UserID: 0, Online: true}
	taggedPeer := &ipnstate.PeerStatus{UserID: tailcfg.UserID(100), Online: true, Tags: makeTags("tag:ci")}
	llmeshPeer := &ipnstate.PeerStatus{UserID: 0, Online: true, Tags: makeTags("tag:llmesh")}

	if !isPeerAuthorized(self, sameUser, "") {
		t.Fatal("expected same non-tagged user peer to be authorized")
	}
	if isPeerAuthorized(self, zeroUser, "") {
		t.Fatal("expected peer with UserID=0 to be rejected when meshTag is empty")
	}
	if isPeerAuthorized(self, taggedPeer, "") {
		t.Fatal("expected tagged peer to be rejected when meshTag is empty")
	}
	if !isPeerAuthorized(self, llmeshPeer, "tag:llmesh") {
		t.Fatal("expected peer with tag:llmesh to be authorized when meshTag=tag:llmesh")
	}
	if isPeerAuthorized(self, taggedPeer, "tag:llmesh") {
		t.Fatal("expected peer with tag:ci to be rejected when meshTag=tag:llmesh")
	}
}

func TestControlHandler_RejectsConnectAndEnforcesAuthAndHost(t *testing.T) {
	var authMu sync.RWMutex
	lastAuthURL := ""
	proxyCalled := false
	capturedProxyAuth := "not-stripped"

	outbound := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		proxyCalled = true
		capturedProxyAuth = r.Header.Get("Proxy-Authorization")
		w.WriteHeader(http.StatusOK)
	})

	fc := &fakeInboundClient{status: newTestStatus()}
	handler := newControlHandler(fc, outbound, 11437, 11436, "", "secret-token", &authMu, &lastAuthURL)

	// CONNECT must be disabled.
	req := httptest.NewRequest(http.MethodConnect, "100.64.0.2:22", nil)
	rec := httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusMethodNotAllowed {
		t.Fatalf("expected 405 for CONNECT, got %d", rec.Code)
	}

	// /peers with spoofed Host must return 403.
	req = httptest.NewRequest(http.MethodGet, "/peers", nil)
	req.Host = "evil.example:11437"
	req.Header.Set("Authorization", "Bearer secret-token")
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for non-loopback Host, got %d", rec.Code)
	}

	// /peers without Bearer token must return 401.
	req = httptest.NewRequest(http.MethodGet, "/peers", nil)
	req.Host = "127.0.0.1:11437"
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusUnauthorized {
		t.Fatalf("expected 401 for missing Bearer token, got %d", rec.Code)
	}

	// /peers with valid token must return 200.
	req = httptest.NewRequest(http.MethodGet, "/peers", nil)
	req.Host = "127.0.0.1:11437"
	req.Header.Set("Authorization", "Bearer secret-token")
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK {
		t.Fatalf("expected 200 for valid /peers request, got %d", rec.Code)
	}

	// Outbound proxy without Proxy-Authorization must return 407.
	req = httptest.NewRequest(http.MethodGet, "http://100.64.0.2:11436/_llmesh/status", nil)
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusProxyAuthRequired {
		t.Fatalf("expected 407 for missing Proxy-Authorization, got %d", rec.Code)
	}

	basicHeader := "Basic " + base64.StdEncoding.EncodeToString([]byte("llmesh:secret-token"))

	// Outbound proxy to unauthorized peer must return 403.
	req = httptest.NewRequest(http.MethodGet, "http://100.64.0.3:11436/_llmesh/status", nil)
	req.Header.Set("Proxy-Authorization", basicHeader)
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for unauthorized peer target, got %d", rec.Code)
	}

	// Outbound proxy to wrong port on authorized peer must return 403.
	req = httptest.NewRequest(http.MethodGet, "http://100.64.0.2:22/", nil)
	req.Header.Set("Proxy-Authorization", basicHeader)
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for wrong target port, got %d", rec.Code)
	}

	// Outbound proxy to authorized peer on meshPort succeeds and strips Proxy-Authorization.
	req = httptest.NewRequest(http.MethodGet, "http://100.64.0.2:11436/_llmesh/status", nil)
	req.Header.Set("Proxy-Authorization", basicHeader)
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK || !proxyCalled {
		t.Fatalf("expected 200 and forwarded request, got %d (called=%v)", rec.Code, proxyCalled)
	}
	if capturedProxyAuth != "" {
		t.Fatalf("expected Proxy-Authorization to be stripped, got %q", capturedProxyAuth)
	}
}

func TestInboundHandler_EnforcesWhoIsAndReplacesSidecarToken(t *testing.T) {
	capturedToken := ""
	capturedHost := ""
	downstream := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		capturedToken = r.Header.Get(sidecarTokenHeader)
		capturedHost = r.Host
		w.WriteHeader(http.StatusOK)
	})

	// Unauthorized user must be rejected with 403.
	fc := &fakeInboundClient{
		status: newTestStatus(),
		who: &apitype.WhoIsResponse{
			Node: &tailcfg.Node{User: tailcfg.UserID(999)},
		},
	}
	handler := newInboundHandler(fc, downstream, "127.0.0.1:11436", "", "real-inbound-token")

	req := httptest.NewRequest(http.MethodGet, "/_llmesh/status", nil)
	req.Host = "100.64.0.2:11436"
	req.RemoteAddr = "100.64.0.3:54321"
	req.Header.Set(sidecarTokenHeader, "spoofed")
	rec := httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusForbidden {
		t.Fatalf("expected 403 for unauthorized inbound caller, got %d", rec.Code)
	}

	// Authorized user succeeds, Host is rewritten to loopback target, and spoofed token is replaced.
	fc.who = &apitype.WhoIsResponse{
		Node: &tailcfg.Node{User: tailcfg.UserID(100)},
	}
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK {
		t.Fatalf("expected 200 for authorized inbound caller, got %d", rec.Code)
	}
	if capturedToken != "real-inbound-token" {
		t.Fatalf("expected %q, got %q", "real-inbound-token", capturedToken)
	}
	if capturedHost != "127.0.0.1:11436" {
		t.Fatalf("expected Host rewritten to %q, got %q", "127.0.0.1:11436", capturedHost)
	}
}

func TestControlHandler_LogoutRequiresAuthAndCallsLogout(t *testing.T) {
	var authMu sync.RWMutex
	lastAuthURL := "https://login.tailscale.com/a/old"
	fc := &fakeInboundClient{status: newTestStatus()}
	handler := newControlHandler(fc, http.NotFoundHandler(), 11437, 11436, "", "secret-token", &authMu, &lastAuthURL)

	// Bad Host must return 403.
	req := httptest.NewRequest(http.MethodPost, "/logout", nil)
	req.Host = "evil.example:11437"
	req.Header.Set("Authorization", "Bearer secret-token")
	rec := httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusForbidden || fc.logoutCalled {
		t.Fatalf("expected 403 without calling Logout, got %d (called=%v)", rec.Code, fc.logoutCalled)
	}

	// Missing token must return 401.
	req = httptest.NewRequest(http.MethodPost, "/logout", nil)
	req.Host = "127.0.0.1:11437"
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusUnauthorized || fc.logoutCalled {
		t.Fatalf("expected 401 without calling Logout, got %d (called=%v)", rec.Code, fc.logoutCalled)
	}

	// Valid token returns 200, calls Logout, and clears cached auth URL.
	req = httptest.NewRequest(http.MethodPost, "/logout", nil)
	req.Host = "127.0.0.1:11437"
	req.Header.Set("Authorization", "Bearer secret-token")
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK || !fc.logoutCalled {
		t.Fatalf("expected 200 and Logout called, got %d (called=%v)", rec.Code, fc.logoutCalled)
	}
	if lastAuthURL != "" {
		t.Fatalf("expected lastAuthURL to be cleared, got %q", lastAuthURL)
	}
}

func TestControlHandler_LoginRequiresAuthAndStartsInteractiveLogin(t *testing.T) {
	var authMu sync.RWMutex
	lastAuthURL := ""
	fc := &fakeInboundClient{status: newTestStatus()}
	handler := newControlHandler(fc, http.NotFoundHandler(), 11437, 11436, "", "secret-token", &authMu, &lastAuthURL)

	// Missing token must return 401.
	req := httptest.NewRequest(http.MethodPost, "/login", nil)
	req.Host = "127.0.0.1:11437"
	rec := httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusUnauthorized || fc.loginCalled {
		t.Fatalf("expected 401 without calling StartLoginInteractive, got %d (called=%v)", rec.Code, fc.loginCalled)
	}

	// Valid token returns 200 and calls StartLoginInteractive.
	req = httptest.NewRequest(http.MethodPost, "/login", nil)
	req.Host = "127.0.0.1:11437"
	req.Header.Set("Authorization", "Bearer secret-token")
	rec = httptest.NewRecorder()
	handler.ServeHTTP(rec, req)
	if rec.Code != http.StatusOK || !fc.loginCalled {
		t.Fatalf("expected 200 and StartLoginInteractive called, got %d (called=%v)", rec.Code, fc.loginCalled)
	}
}
