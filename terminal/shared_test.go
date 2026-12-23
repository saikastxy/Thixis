package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net"
	"strings"
	"testing"
	"time"

	"golang.org/x/crypto/ssh"
)

func desktopTestKey(n byte) string {
	return base64.StdEncoding.EncodeToString(bytes.Repeat([]byte{n}, 32))
}

func TestSharedControlPipe(t *testing.T) {
	ctx, stop := context.WithCancel(context.Background())
	defer stop()
	var grants desktopGrants
	peer := net.ParseIP("192.168.1.42")
	first, second := strings.Repeat("a", 32), strings.Repeat("b", 32)
	command := func(line, want string) {
		t.Helper()
		buf := []byte(line)
		if got := grants.command(ctx, buf, peer.Equal); got != want {
			t.Fatalf("control pipe got %q, want %q", got, want)
		}
		if !bytes.Equal(buf, make([]byte, len(buf))) {
			t.Fatal("control pipe retained the command")
		}
	}
	add := func(id, code string) string { return "ADD " + id + " " + peer.String() + " " + code }
	command(add(first, fixtureCode), "ERROR "+first)
	command("ADD "+first+" 192.168.1.43 "+desktopTestKey(1), "ERROR "+first)
	command(add(first, desktopTestKey(1)), "READY "+first)
	command(add(first, desktopTestKey(2)), "ERROR "+first)
	command(add(second, desktopTestKey(1)), "ERROR "+second)
	legacy := func() *desktopGrant { return grants.selectGrant(strings.NewReader(pairingVersion), peer) }
	grant := legacy()
	if grant == nil || grants.selectGrant(strings.NewReader(pairingVersion), net.ParseIP("192.168.1.43")) != nil {
		t.Fatal("failed to bind legacy access to the desktop's source IP")
	}
	header := attachedVersion + string(grant.selector[:])
	if grants.selectGrant(strings.NewReader(header), net.ParseIP("192.168.1.43")) != nil {
		t.Fatal("selector alone matched an unrelated device")
	}
	command(add(second, desktopTestKey(2)), "READY "+second)
	if legacy() != nil || grants.selectGrant(strings.NewReader(header), peer) != grant {
		t.Fatal("ambiguous legacy client or incorrect desktop selected")
	}
	command("REMOVE "+first, "REMOVED "+first)
	if grant.ctx.Err() == nil || grants.selectGrant(strings.NewReader(header), peer) != nil || legacy() == nil {
		t.Fatal("revoked desktop remained authorized or displaced another desktop")
	}
	command("REMOVE "+first, "ERROR "+first)
	stop()
	if legacy() != nil {
		t.Fatal("desktop authorization outlived parent")
	}
}

func checkHangup(t *testing.T, session *ssh.Session) {
	t.Helper()
	done := make(chan error, 1)
	go func() { done <- session.Wait() }()
	select {
	case err := <-done:
		var exit *ssh.ExitError
		if !errors.As(err, &exit) || exit.Signal() != string(ssh.SIGHUP) {
			t.Fatalf("expected explicit host hangup, got %v", err)
		}
		if code, message, notify := terminalFailure(err, false); code == 0 || message != terminalHangup || notify {
			t.Fatalf("incorrect GUI hangup: %d %q notify=%v", code, message, notify)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("revoked shell did not close")
	}
}

func TestSharedDesktopTerminals(t *testing.T) {
	ctx, stop := context.WithCancel(context.Background())
	var grants desktopGrants
	service := terminalService{shared: &grants, log: io.Discard}
	peer := net.ParseIP("127.0.0.1")
	started := make(chan uint16, maxDesktopGrants)
	resized := make(chan uint16, maxDesktopGrants)
	address := testServiceListener(t, ctx, stop, service, func(_ ssh.Channel, size terminalSize, changes <-chan terminalSize, done <-chan struct{}) (uint32, error) {
		started <- size.cols
		for {
			select {
			case <-done:
				return 1, errors.New("session ended")
			case next := <-changes:
				resized <- next.cols
			}
		}
	})
	var sessions []*ssh.Session
	for n := range maxDesktopGrants {
		key := desktopTestKey(byte(n))
		if !grants.add(ctx, fmt.Sprint(n), peer, []byte(key)) {
			t.Fatal("grant creation failed")
		}
		configure := attachedClientConfig
		if n == 0 {
			configure = pairedClientConfig // older Controller, sole grant at connection time
		}
		client, err := testClient(t, address, key, configure)
		if err != nil {
			t.Fatal(err)
		}
		session, err := client.NewSession()
		if err != nil {
			t.Fatal(err)
		}
		if err := session.RequestPty("xterm", 24, 80+n, nil); err != nil {
			t.Fatal(err)
		}
		if err := session.Shell(); err != nil {
			t.Fatal(err)
		}
		select {
		case cols := <-started:
			if cols != uint16(80+n) {
				t.Fatal("wrong PTY started")
			}
		case <-time.After(2 * time.Second):
			t.Fatal("PTY did not start")
		}
		sessions = append(sessions, session)
	}
	if grants.add(ctx, "extra", peer, []byte(desktopTestKey(9))) {
		t.Fatal("accepted too many desktop grants")
	}
	// Choosing a valid selector still requires that grant's own password.
	wrongPassword := func(wire io.ReadWriter, code []byte) (*ssh.ClientConfig, error) {
		selector, _ := selectorForKey(code)
		return pairedClientConfigWithHeader(wire, []byte(desktopTestKey(2)), attachedVersion+string(selector[:]))
	}
	if _, err := testClient(t, address, desktopTestKey(1), wrongPassword); err != errPairing {
		t.Fatalf("expected independent verifier, got %v", err)
	}
	if !grants.remove("1") {
		t.Fatal("grant missing")
	}
	checkHangup(t, sessions[1])
	if _, err := testClient(t, address, desktopTestKey(1), attachedClientConfig); err == nil {
		t.Fatal("revoked key reconnected")
	}
	for i, session := range sessions {
		if i == 1 {
			continue
		}
		if err := session.WindowChange(30, 130+i); err != nil {
			t.Fatal(err)
		}
		select {
		case cols := <-resized:
			if cols != uint16(130+i) {
				t.Fatal("resize sent to wrong shell")
			}
		case <-time.After(2 * time.Second):
			t.Fatalf("revoking another desktop stopped session %d", i)
		}
	}
	agent, err := testClient(t, address, desktopTestKey(0), attachedClientConfig)
	if err != nil {
		t.Fatal(err)
	}
	command, err := agent.NewSession()
	if err != nil {
		t.Fatal(err)
	}
	output, err := command.Output("echo shared-agent")
	if err != nil || strings.TrimSpace(string(output)) != "shared-agent" {
		t.Fatalf("Agent command returned %q, %v", output, err)
	}
	stop()
	for i, session := range sessions {
		if i != 1 {
			checkHangup(t, session)
		}
	}
}

func TestUnexpectedTerminalEOF(t *testing.T) {
	for _, agent := range []bool{false, true} {
		err := &ssh.ExitMissingError{}
		code, message, notify := terminalFailure(err, agent)
		if code == 0 || !notify || !strings.Contains(message, "连接意外中断") || strings.Contains(message, err.Error()) {
			t.Fatalf("lost status was hidden or leaked raw SSH error: %d %q", code, message)
		}
	}
}

func TestSharedParallelConnections(t *testing.T) {
	ctx, stop := context.WithCancel(context.Background())
	var grants desktopGrants
	address := testServiceListener(t, ctx, stop, terminalService{shared: &grants, log: io.Discard}, nil)
	for n := range maxDesktopGrants {
		if !grants.add(ctx, fmt.Sprint(n), net.ParseIP("127.0.0.1"), []byte(desktopTestKey(byte(n)))) {
			t.Fatal("grant creation failed")
		}
	}
	// Two sessions on each of four desktops, all originating at the same IP.
	start := make(chan struct{})
	results := make(chan error, maxTerminalConnections)
	for n := range maxTerminalConnections {
		go func() {
			<-start
			_, err := testClient(t, address, desktopTestKey(byte(n%maxDesktopGrants)), attachedClientConfig)
			results <- err
		}()
	}
	close(start)
	for range maxTerminalConnections {
		if err := <-results; err != nil {
			t.Error(err)
		}
	}
}

func TestSharedHandshakeQueueLimit(t *testing.T) {
	var limiter handshakeLimiter
	now := time.Now()
	for range 4 {
		limiter.finish(limiter.begin("one", now), false, now)
	}
	last := limiter.begin("one", now)
	if attempt, changed := limiter.reserve("one", now); attempt != nil || changed == nil {
		t.Fatal("parallel client did not wait behind final pending check")
	}
	if limiter.wait(context.Background(), "one", now.Add(20*time.Millisecond)) != nil {
		t.Fatal("queue exceeded remaining attempts")
	}
	limiter.finish(last, false, now)
	if attempt, changed := limiter.reserve("one", now); attempt != nil || changed != nil {
		t.Fatal("client queued after all attempts had failed")
	}
}
