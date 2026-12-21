package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/base64"
	"io"
	"net"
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
	cancel context.CancelFunc
}

func startTestClipboard(t *testing.T, raw net.Conn, host bool, timeout time.Duration, onLAN func() bool) *clipboardTestSide {
	t.Helper()
	return startTestClipboardAuth(t, raw, host, timeout, onLAN, clipboardAuth{})
}

func startTestClipboardAuth(t *testing.T, raw net.Conn, host bool, timeout time.Duration, onLAN func() bool, auth clipboardAuth) *clipboardTestSide {
	t.Helper()
	ctx, cancel := context.WithCancel(context.Background())
	s := &clipboardTestSide{make(chan string, 1), make(chan bool, 1), make(chan clipboardTestResult, 1), cancel}
	t.Cleanup(cancel)
	go func() {
		auth.confirm = func(ctx context.Context, ip net.IP) bool {
			s.prompt <- ip.String()
			select {
			case <-ctx.Done():
				return false
			case yes := <-s.answer:
				return yes
			}
		}
		link, err := pairClipboardSocket(ctx, raw, host, auth, timeout, onLAN)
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

func TestClipboardOnlyHostApproves(t *testing.T) {
	serverSocket, clientSocket := clipboardSockets(t)
	allowed := func() bool { return true }
	server := startTestClipboard(t, serverSocket, true, 5*time.Second, allowed)
	client := startTestClipboard(t, clientSocket, false, 5*time.Second, allowed)
	if awaitClipboardValue(t, server.prompt) != "127.0.0.1" {
		t.Fatal("host should see the connecting device address")
	}
	select {
	case <-client.prompt:
		t.Fatal("client received a second approval prompt")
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
	checkClipboardLinks(t, a.link, b.link)
}

func testClipboardKey(value byte) []byte {
	return []byte(base64.StdEncoding.EncodeToString(bytes.Repeat([]byte{value}, 32)))
}

func TestClipboardActivationPipe(t *testing.T) {
	secret := string(testClipboardKey(1))
	for _, invalid := range []string{"", "CODE " + secret, "CODE \r\n", "CODE short\n",
		"CODE " + strings.Repeat("a", 44) + "\n", "KEY " + secret + "\n"} {
		if _, err := readClipboardKey(bufio.NewReader(strings.NewReader(invalid))); err == nil {
			t.Fatal("malformed activation was accepted")
		}
	}
	input := bufio.NewReaderSize(strings.NewReader("CODE "+secret+"\r\nsend\n"+strings.Repeat("x", 600)), 512)
	key, err := readClipboardKey(input)
	if err != nil {
		t.Fatal(err)
	}
	if command, err := input.ReadString('\n'); err != nil || command != "send\n" {
		t.Fatal("buffered send command was lost")
	}
	if _, err := io.ReadAll(input); err != nil || string(key) != secret {
		t.Fatal("further reads changed the activation key")
	}
}

func TestAttachedClipboardEndsWithDesktop(t *testing.T) {
	a, b := clipboardSockets(t)
	allowed := func() bool { return true }
	server := startTestClipboardAuth(t, a, true, time.Second, allowed,
		clipboardAuth{key: testClipboardKey(1), peer: net.ParseIP("127.0.0.1")})
	client := startTestClipboardAuth(t, b, false, time.Second, allowed, clipboardAuth{key: testClipboardKey(1)})
	host, peer := awaitClipboardValue(t, server.result), awaitClipboardValue(t, client.result)
	if host.err != nil || peer.err != nil {
		t.Fatalf("direct connection failed: %v, %v", host.err, peer.err)
	}
	defer host.link.Close()
	defer peer.link.Close()
	server.cancel()
	stopped := make(chan error, 1)
	go func() { _, err := peer.link.Read(make([]byte, 1)); stopped <- err }()
	if awaitClipboardValue(t, stopped) == nil {
		t.Fatal("desktop cancellation did not stop the clipboard")
	}
}

func TestAttachedClipboard(t *testing.T) {
	for _, tc := range []struct {
		name                 string
		peer                 string
		serverKey, clientKey []byte
		ok                   bool
	}{
		{"direct", "127.0.0.1", testClipboardKey(1), testClipboardKey(1), true},
		{"wrong key", "127.0.0.1", testClipboardKey(1), testClipboardKey(2), false},
		{"wrong peer", "127.0.0.2", testClipboardKey(1), testClipboardKey(1), false},
		{"missing peer", "", testClipboardKey(1), testClipboardKey(1), false},
		{"malformed key", "127.0.0.1", []byte("short"), []byte("short"), false},
		{"standalone client", "127.0.0.1", testClipboardKey(1), nil, false},
		{"standalone host", "", nil, testClipboardKey(1), false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			serverSocket, clientSocket := clipboardSockets(t)
			allowed := func() bool { return true }
			server := startTestClipboardAuth(t, serverSocket, true, time.Second, allowed, clipboardAuth{
				key: tc.serverKey, peer: net.ParseIP(tc.peer),
			})
			client := startTestClipboardAuth(t, clientSocket, false, time.Second, allowed, clipboardAuth{key: tc.clientKey})
			a, b := awaitClipboardValue(t, server.result), awaitClipboardValue(t, client.result)
			if len(server.prompt)+len(client.prompt) != 0 {
				t.Fatal("desktop activation unexpectedly asked for manual approval")
			}
			if tc.ok {
				if a.err != nil || b.err != nil {
					t.Fatalf("direct connection failed: %v, %v", a.err, b.err)
				}
				checkClipboardLinks(t, a.link, b.link)
			} else if a.err == nil || b.err == nil || a.link != nil || b.link != nil {
				t.Fatal("invalid desktop authorization established a clipboard connection")
			}
		})
	}
}

func checkClipboardLinks(t *testing.T, a, b *clipboardLink) {
	t.Helper()
	defer a.Close()
	defer b.Close()
	if !a.Peer.Equal(net.IPv4(127, 0, 0, 1)) || !b.Peer.Equal(a.Peer) {
		t.Fatal("wrong peer address")
	}
	for i, side := range []*clipboardLink{a, b} {
		target := []*clipboardLink{b, a}[i]
		const message = "双向 clipboard test"
		if _, err := io.WriteString(side, message); err != nil {
			t.Fatal(err)
		}
		buf := make([]byte, len(message))
		if _, err := io.ReadFull(target, buf); err != nil || string(buf) != message {
			t.Fatalf("bad clipboard stream: %q %v", buf, err)
		}
	}
	if ok, _, err := b.conn.SendRequest("tcpip-forward", true, nil); err != nil || ok {
		t.Fatal("unexpected global request accepted")
	}
	if _, _, err := b.conn.OpenChannel("session", nil); err == nil {
		t.Fatal("additional SSH session accepted")
	}
	if ok, err := b.ReadWriter.(ssh.Channel).SendRequest("exec", true, nil); err != nil || ok {
		t.Fatal("exec request accepted")
	}
	if err := b.Close(); err != nil {
		t.Fatal(err)
	}
	if _, err := a.Read(make([]byte, 1)); err == nil {
		t.Fatal("closed peer still has a clipboard")
	}
}

func TestClipboardRefusalAndTimeout(t *testing.T) {
	for _, tc := range []struct {
		name         string
		cancelClient bool
		expire       bool
	}{
		{"host refuses", false, false}, {"client cancels", true, false}, {"host times out", false, true},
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
			if tc.cancelClient {
				b.Close()
			} else if !tc.expire {
				server.answer <- false
			}
			localResult := awaitClipboardValue(t, server.result)
			peerResult := awaitClipboardValue(t, client.result)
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
			c, _, _, err := clipboardSSH(b, false, nil)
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
	onLAN.Store(false)
	server.answer <- true
	for _, s := range []*clipboardTestSide{server, client} {
		if r := awaitClipboardValue(t, s.result); r.err == nil || r.link != nil {
			t.Fatal("route change allowed the connection")
		}
	}
}
