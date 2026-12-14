package main

import (
	"context"
	"io"
	"net"
	"regexp"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"golang.org/x/crypto/ssh"
)

// Only loopback sockets and in-memory payloads are used by these tests.
func clipboardSockets(t *testing.T) (net.Conn, net.Conn) {
	t.Helper()
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	client, err := net.Dial("tcp4", l.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	server, err := l.Accept()
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { server.Close() })
	return server, client
}

type clipboardTestResult struct {
	link *clipboardLink
	err  error
}
type clipboardTestSide struct {
	prompt chan string
	answer chan bool
	result chan clipboardTestResult
}

func startTestClipboard(t *testing.T, raw net.Conn, host bool, timeout time.Duration, onLAN func() bool) *clipboardTestSide {
	t.Helper()
	s := &clipboardTestSide{make(chan string, 1), make(chan bool, 1), make(chan clipboardTestResult, 1)}
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel)
	go func() {
		link, err := pairClipboardSocket(ctx, raw, host, func(ctx context.Context, ip net.IP, code string) bool {
			s.prompt <- ip.String() + " " + code
			select {
			case <-ctx.Done():
				return false
			case yes := <-s.answer:
				return yes
			}
		}, timeout, onLAN)
		s.result <- clipboardTestResult{link, err}
	}()
	return s
}

func awaitClipboardValue[T any](t *testing.T, values <-chan T) T {
	t.Helper()
	select {
	case v := <-values:
		return v
	case <-time.After(7 * time.Second):
		t.Fatal("clipboard pairing timed out")
		var zero T
		return zero
	}
}

func TestClipboardBothUsersMustApprove(t *testing.T) {
	serverSocket, clientSocket := clipboardSockets(t)
	allowed := func() bool { return true }
	server := startTestClipboard(t, serverSocket, true, 5*time.Second, allowed)
	client := startTestClipboard(t, clientSocket, false, 5*time.Second, allowed)
	serverCode := awaitClipboardValue(t, server.prompt)
	clientCode := awaitClipboardValue(t, client.prompt)
	if serverCode != clientCode || !regexp.MustCompile("^127\\.0\\.0\\.1 [0-9A-F]{4}(-[0-9A-F]{4}){5}$").MatchString(serverCode) {
		t.Fatal("each user should see the peer address and the same 96-bit code")
	}
	client.answer <- true
	select {
	case <-client.result:
		t.Fatal("client could use the clipboard before server consent")
	case <-server.result:
		t.Fatal("server could use the clipboard before local consent")
	case <-time.After(30 * time.Millisecond):
	}
	server.answer <- true
	a, b := awaitClipboardValue(t, server.result), awaitClipboardValue(t, client.result)
	if a.err != nil || b.err != nil {
		t.Fatalf("pair failed: %v, %v", a.err, b.err)
	}
	defer a.link.Close()
	defer b.link.Close()
	if !a.link.Peer.Equal(net.IPv4(127, 0, 0, 1)) || !b.link.Peer.Equal(a.link.Peer) {
		t.Fatal("wrong peer address")
	}
	for i, side := range []*clipboardLink{a.link, b.link} {
		target := []*clipboardLink{b.link, a.link}[i]
		const message = "双向 clipboard test"
		if _, err := io.WriteString(side, message); err != nil {
			t.Fatal(err)
		}
		buf := make([]byte, len(message))
		if _, err := io.ReadFull(target, buf); err != nil || string(buf) != message {
			t.Fatalf("bad clipboard stream: %q %v", buf, err)
		}
	}
	if ok, _, err := b.link.conn.SendRequest("tcpip-forward", true, nil); err != nil || ok {
		t.Fatal("unexpected global request accepted")
	}
	if _, _, err := b.link.conn.OpenChannel("session", nil); err == nil {
		t.Fatal("additional SSH session accepted")
	}
	if ok, err := b.link.ReadWriter.(ssh.Channel).SendRequest("exec", true, nil); err != nil || ok {
		t.Fatal("exec request accepted")
	}
	if err := b.link.Close(); err != nil {
		t.Fatal(err)
	}
	if _, err := a.link.Read(make([]byte, 1)); err == nil {
		t.Fatal("closed peer still has a clipboard")
	}
}

func TestClipboardRefusalAndTimeout(t *testing.T) {
	for _, tc := range []struct {
		name       string
		rejectHost bool
		expire     bool
	}{
		{"host refuses", true, false}, {"client refuses", false, false}, {"host times out", true, true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			a, b := clipboardSockets(t)
			serverTimeout := 5 * time.Second
			if tc.expire {
				serverTimeout = 250 * time.Millisecond
			}
			route := func() bool { return true }
			server := startTestClipboard(t, a, true, serverTimeout, route)
			client := startTestClipboard(t, b, false, 5*time.Second, route)
			awaitClipboardValue(t, server.prompt)
			awaitClipboardValue(t, client.prompt)
			local, peer := server, client
			if !tc.rejectHost {
				local, peer = client, server
			}
			if !tc.expire {
				local.answer <- false
			}
			localResult := awaitClipboardValue(t, local.result)
			peerResult := awaitClipboardValue(t, peer.result)
			if localResult.link != nil || localResult.err == nil || peerResult.link != nil || peerResult.err == nil {
				t.Fatal("refusal or timeout released a clipboard stream")
			}
			if !strings.Contains(peerResult.err.Error(), "对方") ||
				(!strings.Contains(peerResult.err.Error(), "拒绝") && !strings.Contains(peerResult.err.Error(), "超时")) {
				t.Fatalf("missing peer decision: %v", peerResult.err)
			}
		})
	}
}

func TestClipboardRejectsOtherChannelsAndRoutes(t *testing.T) {
	for _, kind := range []string{"session", "direct-tcpip"} {
		t.Run(kind, func(t *testing.T) {
			a, b := clipboardSockets(t)
			server := startTestClipboard(t, a, true, 5*time.Second, func() bool { return true })
			c, _, _, err := clipboardSSH(b, false)
			if err != nil {
				t.Fatal(err)
			}
			defer c.Close()
			if _, _, err := c.OpenChannel(kind, nil); err == nil {
				t.Fatal("non-clipboard channel accepted")
			}
			if r := awaitClipboardValue(t, server.result); r.err == nil || r.link != nil {
				t.Fatal("unexpected server stream")
			}
		})
	}
	a, b := clipboardSockets(t)
	var onLAN atomic.Bool
	onLAN.Store(true)
	server := startTestClipboard(t, a, true, 5*time.Second, onLAN.Load)
	client := startTestClipboard(t, b, false, 5*time.Second, func() bool { return true })
	awaitClipboardValue(t, server.prompt)
	awaitClipboardValue(t, client.prompt)
	onLAN.Store(false)
	server.answer <- true
	client.answer <- true
	for _, s := range []*clipboardTestSide{server, client} {
		if r := awaitClipboardValue(t, s.result); r.err == nil || r.link != nil {
			t.Fatal("route change allowed the connection")
		}
	}
}
