package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"net"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"golang.org/x/crypto/ssh"
)

func testDirectHost(t *testing.T, prompt func(context.Context, string) bool) (string, context.CancelFunc) {
	t.Helper()
	ctx, stop := context.WithCancel(context.Background())
	auth, err := newDirectTerminal(ctx, prompt)
	if err != nil {
		stop()
		t.Fatal(err)
	}
	return testTerminalListener(t, ctx, stop, auth, nil), stop
}

// Complete the real handshake and open an SSH session, without launching a shell.
func checkDirectSession(address string, identity byte, pin *string) error {
	cfg, err := directConfig(bytes.Repeat([]byte{identity}, ed25519.SeedSize), pin)
	if err != nil {
		return err
	}
	raw, err := net.DialTimeout("tcp4", address, time.Second)
	if err != nil {
		return err
	}
	defer raw.Close()
	raw.SetDeadline(time.Now().Add(5 * time.Second))
	conn, channels, requests, err := ssh.NewClientConn(raw, address, cfg)
	if err != nil {
		return err
	}
	client := ssh.NewClient(conn, channels, requests)
	defer client.Close()
	session, err := client.NewSession()
	if err != nil {
		return err
	}
	session.Close()
	return nil
}

func TestDirectTerminalGrants(t *testing.T) {
	var prompts atomic.Int32
	address, _ := testDirectHost(t, func(ctx context.Context, ip string) bool {
		if ip != "127.0.0.1" {
			t.Errorf("approval showed wrong controller: %s", ip)
		}
		return prompts.Add(1) != 2
	})
	var pin string
	if err := checkDirectSession(address, 1, &pin); err != nil || pin == "" || prompts.Load() != 1 {
		t.Fatalf("first grant: pin=%q prompts=%d err=%v", pin, prompts.Load(), err)
	}
	if err := checkDirectSession(address, 1, &pin); err != nil || prompts.Load() != 1 {
		t.Fatalf("approved client was prompted again: %v", err)
	}
	if err := checkDirectSession(address, 2, &pin); err == nil || prompts.Load() != 2 {
		t.Fatal("another key at the same IP inherited the previous grant")
	}
	if err := checkDirectSession(address, 2, &pin); err != nil || prompts.Load() != 3 {
		t.Fatalf("retry after rejection: %v", err)
	}
	if err := checkDirectSession(address, 1, &pin); err != nil || prompts.Load() != 3 {
		t.Fatalf("second key displaced the first grant: %v", err)
	}
	other, _ := testDirectHost(t, func(context.Context, string) bool {
		t.Error("unexpected host reached client authentication")
		return false
	})
	first := pin
	if err := checkDirectSession(other, 1, &pin); err == nil || !strings.Contains(err.Error(), "被控端身份已更换") || pin != first {
		t.Fatalf("changed host key must be blocked without replacing the original pin: %v", err)
	}
}

func TestDirectTerminalPendingApproval(t *testing.T) {
	waiting := make(chan struct{})
	cancelled := make(chan struct{})
	var prompts atomic.Int32
	address, stop := testDirectHost(t, func(ctx context.Context, ip string) bool {
		switch prompts.Add(1) {
		case 1:
			return true
		case 2:
			close(waiting)
			<-ctx.Done()
			close(cancelled)
			return false
		default:
			t.Error("unexpected extra prompt")
			return false
		}
	})
	var pin string
	if err := checkDirectSession(address, 1, &pin); err != nil {
		t.Fatal(err)
	}
	done := make(chan error, 1)
	go func() {
		var otherPin string
		done <- checkDirectSession(address, 2, &otherPin)
	}()
	select {
	case <-waiting:
	case <-time.After(3 * time.Second):
		t.Fatal("second device did not reach approval")
	}
	if err := checkDirectSession(address, 1, &pin); err != nil {
		t.Fatalf("pending approval blocked an authorized agent: %v", err)
	}
	stop()
	select {
	case <-cancelled:
	case <-time.After(3 * time.Second):
		t.Fatal("stopping sharing left a pending approval")
	}
	if err := <-done; err == nil {
		t.Fatal("cancelled request opened a session")
	}
}
