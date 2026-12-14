package main

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net"
	"strings"
	"testing"
	"time"

	"golang.org/x/crypto/ssh"
)

const fixtureCode = " 实验终端🔑42 "

// Use the production listener and both real handshakes with a loopback-only
// fixture in place of the OS shell.
func testHost(t *testing.T, run terminalRunner) (string, context.CancelFunc) {
	t.Helper()
	pairing, err := newTerminalPairing([]byte(fixtureCode))
	if err != nil {
		t.Fatal(err)
	}
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	ctx, stop := context.WithCancel(context.Background())
	ended := make(chan error, 1)
	go func() {
		ended <- listenForTerminals(ctx, listener, pairing, net.IP.IsLoopback, run)
	}()
	t.Cleanup(func() {
		stop()
		select {
		case err := <-ended:
			if err != nil {
				t.Error(err)
			}
		case <-time.After(5 * time.Second):
			t.Error("listener outlived stopped sharing")
		}
	})
	return listener.Addr().String(), stop
}

func testConnect(t *testing.T, address, code string) (*ssh.Client, error) {
	t.Helper()
	raw, err := net.DialTimeout("tcp4", address, time.Second)
	if err != nil {
		return nil, err
	}
	raw.SetDeadline(time.Now().Add(5 * time.Second))
	cfg, err := pairedClientConfig(raw, []byte(code))
	if err != nil {
		raw.Close()
		return nil, err
	}
	conn, channels, requests, err := ssh.NewClientConn(raw, address, cfg)
	if err != nil {
		raw.Close()
		return nil, err
	}
	// A real ConPTY and PowerShell startup can take longer than the handshake.
	raw.SetDeadline(time.Now().Add(25 * time.Second))
	client := ssh.NewClient(conn, channels, requests)
	t.Cleanup(func() { client.Close() })
	return client, nil
}

func TestHostRequiresPairingCodeAndInteractivePTY(t *testing.T) {
	neverRun := func(ssh.Channel, terminalSize, <-chan terminalSize, <-chan struct{}) (uint32, error) {
		t.Error("terminal launched without a valid authenticated PTY request")
		return 1, nil
	}
	address, _ := testHost(t, neverRun)
	if _, err := testConnect(t, address, strings.TrimSpace(fixtureCode)); err != errPairing {
		t.Fatalf("mismatched password should fail server verification, got %v", err)
	}
	client, err := testConnect(t, address, fixtureCode)
	if err != nil {
		t.Fatal(err)
	}
	if _, _, err := client.OpenChannel("direct-tcpip", nil); err == nil {
		t.Fatal("TCP forwarding accepted")
	}
	channel, requests, err := client.OpenChannel("session", nil)
	if err != nil {
		t.Fatal(err)
	}
	go ssh.DiscardRequests(requests)
	defer channel.Close()
	for _, req := range []string{"exec", "subsystem", "env", "shell", "pty-req"} {
		ok, err := channel.SendRequest(req, true, nil)
		if err != nil || ok {
			t.Fatalf("unexpected result for %s: ok=%v err=%v", req, ok, err)
		}
	}
	if _, err := testConnect(t, address, fixtureCode); err == nil {
		t.Fatal("a second controller entered an occupied terminal")
	}
}

func TestHostInteractiveResizeAndExitStatus(t *testing.T) {
	fixture := func(ch ssh.Channel, size terminalSize, changes <-chan terminalSize, done <-chan struct{}) (uint32, error) {
		if size != (terminalSize{80, 24}) {
			return 1, fmt.Errorf("wrong initial size")
		}
		var next terminalSize
		select {
		case next = <-changes:
		case <-done:
			return 1, fmt.Errorf("premature disconnect")
		}
		io.WriteString(ch, fmt.Sprintf("%d x %d", next.cols, next.rows))
		return 7, nil
	}
	address, _ := testHost(t, fixture)
	client, err := testConnect(t, address, fixtureCode)
	if err != nil {
		t.Fatal(err)
	}
	session, err := client.NewSession()
	if err != nil {
		t.Fatal(err)
	}
	defer session.Close()
	var output bytes.Buffer
	session.Stdout = &output
	if err := session.RequestPty("xterm-256color", 24, 80, ssh.TerminalModes{}); err != nil {
		t.Fatal(err)
	}
	if err := session.Shell(); err != nil {
		t.Fatal(err)
	}
	if _, err := client.NewSession(); err == nil {
		t.Fatal("multiple shells accepted")
	}
	if err := session.WindowChange(44, 120); err != nil {
		t.Fatal(err)
	}
	exit, ok := session.Wait().(*ssh.ExitError)
	if !ok || exit.ExitStatus() != 7 || output.String() != "120 x 44" {
		t.Fatalf("exit=%v output=%q", exit, output.String())
	}
}

func TestHostRejectsMismatchedClientProof(t *testing.T) {
	address, _ := testHost(t, func(ssh.Channel, terminalSize, <-chan terminalSize, <-chan struct{}) (uint32, error) {
		t.Error("shell started with an invalid client proof")
		return 1, nil
	})
	raw, err := net.DialTimeout("tcp4", address, time.Second)
	if err != nil {
		t.Fatal(err)
	}
	defer raw.Close()
	raw.SetDeadline(time.Now().Add(5 * time.Second))
	cfg, err := pairedClientConfig(raw, []byte(fixtureCode))
	if err != nil {
		t.Fatal(err)
	}
	cfg.Auth = []ssh.AuthMethod{ssh.Password(strings.Repeat("A", 43))}
	if conn, _, _, err := ssh.NewClientConn(raw, address, cfg); err == nil {
		conn.Close()
		t.Fatal("host accepted the wrong client proof")
	}
}

func TestHostDisconnectStopsTerminal(t *testing.T) {
	stopped := make(chan struct{})
	fixture := func(ch ssh.Channel, size terminalSize, changes <-chan terminalSize, done <-chan struct{}) (uint32, error) {
		<-done
		close(stopped)
		return 0, nil
	}
	address, stop := testHost(t, fixture)
	client, err := testConnect(t, address, fixtureCode)
	if err != nil {
		t.Fatal(err)
	}
	session, err := client.NewSession()
	if err != nil {
		t.Fatal(err)
	}
	if err := session.RequestPty("xterm", 24, 80, nil); err != nil {
		t.Fatal(err)
	}
	if err := session.Shell(); err != nil {
		t.Fatal(err)
	}
	session.Close()
	select {
	case <-stopped:
	case <-time.After(3 * time.Second):
		t.Fatal("terminal outlived closed session")
	}
	client.Close()
	reconnected, err := testConnect(t, address, fixtureCode)
	if err != nil {
		t.Fatalf("same password could not reconnect: %v", err)
	}
	stop()
	if err := reconnected.Wait(); err == nil {
		t.Fatal("expected peer to disconnect when sharing stops")
	}
}

func TestPairingPasswordInput(t *testing.T) {
	for _, ending := range []string{"\n", "\r\n"} {
		raw, err := readGUISecret(strings.NewReader("\ufeffCODE " + fixtureCode + ending))
		if err != nil || string(raw) != fixtureCode || validatePairingCode(raw) != nil {
			t.Fatal("native password field lost Unicode or surrounding spaces")
		}
	}
	for _, s := range []string{"short", strings.Repeat(" ", 12), strings.Repeat("x", 65), "1234\n5678", strings.Repeat("🔑", 33)} {
		if validatePairingCode([]byte(s)) == nil {
			t.Fatal("invalid pairing code accepted")
		}
	}
	if _, err := readGUISecret(strings.NewReader("CODE partial")); err == nil {
		t.Fatal("truncated GUI input accepted")
	}
}

func TestHostHandshakeLimits(t *testing.T) {
	now := time.Now()
	var failures []failedLogin
	for n := 0; n < 5; n++ {
		failures = append(failures, failedLogin{"one", now})
	}
	if allowHandshake(&failures, "one", now) || !allowHandshake(&failures, "two", now) {
		t.Fatal("wrong per-address limit")
	}
	for n := 5; n < 30; n++ {
		failures = append(failures, failedLogin{"two", now})
	}
	if allowHandshake(&failures, "three", now) || !allowHandshake(&failures, "one", now.Add(time.Minute)) {
		t.Fatal("wrong global limit or window")
	}
}
