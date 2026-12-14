package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/binary"
	"io"
	"net"
	"strings"
	"sync"
	"testing"
	"time"
)

type memoryClipboard struct {
	mu     sync.Mutex
	text   string
	isText bool
	writes int
	number uint64
	reads  int
	events chan string
}

func (c *memoryClipboard) read() (string, bool, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.reads++
	return c.text, c.isText, nil
}
func (c *memoryClipboard) write(text string) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.text, c.isText = text, true
	c.writes++
	c.number++
	return nil
}
func (c *memoryClipboard) change(text string, ok bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.text, c.isText = text, ok
	c.number++
}
func (c *memoryClipboard) revision() (uint64, bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.number, true
}
func (c *memoryClipboard) expect(t *testing.T, want string) {
	t.Helper()
	select {
	case got := <-c.events:
		if got != want {
			t.Fatalf("event %s, expected %s", got, want)
		}
	case <-time.After(3 * time.Second):
		t.Fatalf("timed out waiting for %s", want)
	}
}

func TestClipboardSyncAcrossTwoSessions(t *testing.T) {
	// Keep the test completely separate from the OS clipboard.
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	left := &memoryClipboard{text: "existing terminal invitation", isText: true, events: make(chan string, 8)}
	right := &memoryClipboard{text: "previous local text", isText: true, events: make(chan string, 8)}
	commands := make(chan clipboardInput)
	lt, rt := make(chan time.Time), make(chan time.Time)
	done := make(chan error, 2)
	go func() {
		done <- syncClipboard(ctx, a, true, commands, lt, clipboardIO{read: left.read, write: left.write, notice: func(s string) { left.events <- s }})
	}()
	go func() {
		done <- syncClipboard(ctx, b, false, nil, rt, clipboardIO{read: right.read, write: right.write, notice: func(s string) { right.events <- s }})
	}()
	left.expect(t, "READY")
	right.expect(t, "READY")
	lt <- time.Now()
	rt <- time.Now()
	if text, _, _ := right.read(); text != "previous local text" {
		t.Fatal("pairing disclosed existing text")
	}
	commands <- clipboardInput{"send", time.Now()}
	left.expect(t, "SENT")
	right.expect(t, "RECEIVED")
	if text, _, _ := right.read(); text != "existing terminal invitation" {
		t.Fatal("manual transfer failed")
	}
	rt <- time.Now()
	right.change("远程文本🙂\n第二行", true)
	rt <- time.Now()
	right.expect(t, "SENT")
	left.expect(t, "RECEIVED")
	if text, _, _ := left.read(); text != "远程文本🙂\n第二行" {
		t.Fatal("UTF-8 reverse transfer failed")
	}
	left.change("", false)
	lt <- time.Now()
	commands <- clipboardInput{"send", time.Now()}
	left.expect(t, "NO_TEXT")
	if text, _, _ := right.read(); text != "远程文本🙂\n第二行" {
		t.Fatal("non-text clipboard cleared peer clipboard")
	}
	cancel()
	for i := 0; i < 2; i++ {
		select {
		case <-done:
		case <-time.After(3 * time.Second):
			t.Fatal("session did not close")
		}
	}
}

func TestClipboardRecopyExistingInvitationAndSuppressEcho(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	secret := make([]byte, 16)
	if _, err := rand.Read(secret); err != nil {
		t.Fatal(err)
	}
	key := testInviteKey(t)
	invitation := encodeInvite(net.IPv4(192, 168, 2, 32), key, secret)
	left := &memoryClipboard{text: invitation, isText: true, number: 5, events: make(chan string, 8)}
	right := &memoryClipboard{text: "local text", isText: true, number: 9, events: make(chan string, 8)}
	serverSocket, clientSocket := clipboardSockets(t)
	route := func() bool { return true }
	server := startTestClipboard(t, serverSocket, true, 5*time.Second, route)
	client := startTestClipboard(t, clientSocket, false, 5*time.Second, route)
	if awaitClipboardValue(t, server.prompt) != awaitClipboardValue(t, client.prompt) {
		t.Fatal("clipboard session code mismatch")
	}
	server.answer <- true
	client.answer <- true
	a, b := awaitClipboardValue(t, server.result), awaitClipboardValue(t, client.result)
	if a.err != nil || b.err != nil {
		t.Fatalf("clipboard pairing failed: %v, %v", a.err, b.err)
	}
	defer a.link.Close()
	defer b.link.Close()
	lt, rt := make(chan time.Time), make(chan time.Time)
	done := make(chan error, 2)
	start := func(link io.ReadWriteCloser, host bool, c *memoryClipboard, tick <-chan time.Time) {
		go func() {
			done <- syncClipboard(ctx, link, host, nil, tick, clipboardIO{read: c.read, write: c.write, revision: c.revision,
				notice: func(s string) { c.events <- s }})
		}()
	}
	start(a.link, true, left, lt)
	start(b.link, false, right, rt)
	left.expect(t, "READY")
	right.expect(t, "READY")
	// A second tick waits for the preceding poll to finish.
	lt <- time.Now()
	lt <- time.Now()
	rt <- time.Now()
	rt <- time.Now()
	checkIdle := func(c *memoryClipboard, reads, writes int) {
		t.Helper()
		c.mu.Lock()
		defer c.mu.Unlock()
		if c.reads != reads || c.writes != writes {
			t.Fatalf("reads=%d writes=%d; want %d/%d", c.reads, c.writes, reads, writes)
		}
	}
	checkIdle(left, 0, 0)
	checkIdle(right, 0, 0)
	left.change(invitation, true)
	lt <- time.Now()
	left.expect(t, "SENT")
	right.expect(t, "RECEIVED")
	rt <- time.Now()
	rt <- time.Now()
	checkIdle(right, 0, 1)
	checkIdle(left, 1, 0)
	right.mu.Lock()
	received := right.text
	right.mu.Unlock()
	parsed, err := parseInvite(received)
	if err != nil || received != invitation || parsed.ip.String() != "192.168.2.32" || !bytes.Equal(parsed.key.Marshal(), key.Marshal()) {
		t.Fatal("the received clipboard is not the same usable terminal invitation")
	}

	// A later user copy of that same incoming value is a new local action.
	right.change(invitation, true)
	rt <- time.Now()
	right.expect(t, "SENT")
	left.expect(t, "RECEIVED")
	lt <- time.Now()
	lt <- time.Now()
	checkIdle(left, 1, 1)
	checkIdle(right, 1, 1)
	right.change("双向剪贴板🙂", true)
	rt <- time.Now()
	right.expect(t, "SENT")
	left.expect(t, "RECEIVED")
	if text, ok, _ := left.read(); !ok || text != "双向剪贴板🙂" {
		t.Fatal("reverse text update failed")
	}
	cancel()
	for i := 0; i < 2; i++ {
		select {
		case err := <-done:
			if err != nil {
				t.Fatal(err)
			}
		case <-time.After(3 * time.Second):
			t.Fatal("clipboard did not stop")
		}
	}
}

func TestClipboardFrameLimits(t *testing.T) {
	for _, s := range []string{"bad\x00text", "\xff", strings.Repeat("x", maxClipboardBytes+1)} {
		if validClipboardText(s) {
			t.Fatal("invalid local clipboard accepted")
		}
	}
	for _, size := range []uint32{maxClipboardBytes + 1, ^uint32(0)} {
		b := make([]byte, 12)
		binary.BigEndian.PutUint64(b, 1)
		binary.BigEndian.PutUint32(b[8:], size)
		if _, err := receiveText(bytes.NewReader(b)); err == nil {
			t.Fatal("oversize frame accepted")
		}
	}
	var wire bytes.Buffer
	if err := sendText(&wire, 1, strings.Repeat("x", maxClipboardBytes)); err != nil {
		t.Fatal(err)
	}
	u, err := receiveText(&wire)
	if err != nil || len(u.text) != maxClipboardBytes {
		t.Fatal("boundary failed", err)
	}
}
