package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"os"
	"os/signal"
	"sync"

	"golang.org/x/crypto/ssh"
)

const (
	attachedVersion  = "LANT3"
	maxDesktopGrants = 4
)

// Only desktop-generated, random 32-byte keys use a public routing hint.
// It selects a verifier, never authorizes a connection. Human pairing codes
// continue to use the original handshake without any hint.
type grantSelector [16]byte

func selectorForKey(code []byte) (grantSelector, error) {
	var key [32]byte
	defer clear(key[:])
	if len(code) != base64.StdEncoding.EncodedLen(len(key)) || code[len(code)-1] != '=' {
		return grantSelector{}, errPairing
	}
	n, err := base64.StdEncoding.Strict().Decode(key[:], code)
	if err != nil || n != len(key) {
		return grantSelector{}, errPairing
	}
	digest := sha256.Sum256(key[:])
	return grantSelector(digest[:16]), nil
}

func attachedClientConfig(raw io.ReadWriter, code []byte) (*ssh.ClientConfig, error) {
	selector, err := selectorForKey(code)
	if err != nil {
		return nil, err
	}
	return pairedClientConfigWithHeader(raw, code, attachedVersion+string(selector[:]))
}

type desktopGrant struct {
	peer     net.IP
	selector grantSelector
	pairing  *terminalPairing
	ctx      context.Context
	cancel   context.CancelFunc
}

func (g *desktopGrant) accept(raw net.Conn) (*ssh.ServerConn, <-chan ssh.NewChannel, <-chan *ssh.Request, error) {
	cfg, err := g.pairing.serverConfigAfterVersion(raw)
	if err != nil {
		return nil, nil, nil, err
	}
	return ssh.NewServerConn(raw, cfg)
}

type desktopGrants struct {
	mu      sync.Mutex
	entries map[string]*desktopGrant
}

// The parent Host serializes control messages on its private stdin pipe.
// Never hold the grant lock during a handshake or password derivation.
func (d *desktopGrants) add(ctx context.Context, id string, peer net.IP, code []byte) bool {
	selector, err := selectorForKey(code)
	if err != nil {
		return false
	}
	pairing, err := newTerminalPairing(code)
	if err != nil {
		return false
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	if ctx.Err() != nil || len(d.entries) >= maxDesktopGrants || d.entries[id] != nil {
		return false
	}
	for _, existing := range d.entries {
		if existing.selector == selector {
			return false
		}
	}
	if d.entries == nil {
		d.entries = make(map[string]*desktopGrant)
	}
	lifetime, cancel := context.WithCancel(ctx)
	d.entries[id] = &desktopGrant{peer, selector, pairing, lifetime, cancel}
	return true
}

func (d *desktopGrants) remove(id string) bool {
	d.mu.Lock()
	defer d.mu.Unlock()
	grant := d.entries[id]
	if grant == nil {
		return false
	}
	delete(d.entries, id)
	grant.cancel()
	return true
}

func (d *desktopGrants) selectGrant(wire io.Reader, peer net.IP) *desktopGrant {
	var version [len(pairingVersion)]byte
	if _, err := io.ReadFull(wire, version[:]); err != nil {
		return nil
	}
	var selector grantSelector
	legacy := string(version[:]) == pairingVersion
	if !legacy {
		if string(version[:]) != attachedVersion {
			return nil
		}
		if _, err := io.ReadFull(wire, selector[:]); err != nil {
			return nil
		}
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	var match *desktopGrant
	for _, grant := range d.entries {
		if !grant.peer.Equal(peer) || grant.ctx.Err() != nil || (!legacy && selector != grant.selector) {
			continue
		}
		if match != nil {
			// Old clients cannot distinguish two desktops at the same IP.
			return nil
		}
		match = grant
	}
	return match
}

func (d *desktopGrants) command(ctx context.Context, line []byte, onLAN func(net.IP) bool) string {
	// Copy only the public identifier. Keeping a substring as a map key
	// would retain the entire command, including its plaintext credential.
	defer clear(line)
	fields := bytes.Fields(line)
	if len(fields) < 2 || len(fields[1]) != 32 {
		return "ERROR -"
	}
	id := string(fields[1])
	if _, err := hex.DecodeString(id); err != nil {
		return "ERROR -"
	}
	switch string(fields[0]) {
	case "ADD":
		if len(fields) == 4 {
			peer := net.ParseIP(string(fields[2]))
			if peer.To4() != nil && peer.IsPrivate() && onLAN(peer) && d.add(ctx, id, peer, fields[3]) {
				return "READY " + id
			}
		}
	case "REMOVE":
		if len(fields) == 2 && d.remove(id) {
			return "REMOVED " + id
		}
	}
	return "ERROR " + id
}

func runSharedHost(bind string) error {
	local := net.ParseIP(bind)
	if _, err := lanInterface(local); err != nil {
		return err
	}
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: local, Port: terminalPort})
	if err != nil {
		return fmt.Errorf("无法在所选局域网地址开启关联终端：%w", err)
	}
	defer listener.Close()
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	onLAN := func(peer net.IP) bool { return directPeer(local, peer) }
	grants := &desktopGrants{}
	if _, err := fmt.Fprintln(os.Stdout, "LISTENING"); err != nil {
		return err
	}
	go func() {
		defer stop() // EOF revokes every grant, including pending handshakes.
		input := bufio.NewScanner(os.Stdin)
		input.Buffer(make([]byte, 256), 1024)
		for input.Scan() {
			reply := grants.command(ctx, input.Bytes(), onLAN)
			if _, err := fmt.Fprintln(os.Stdout, reply); err != nil {
				return
			}
		}
	}()
	service := terminalService{shared: grants, log: os.Stderr}
	return service.listen(ctx, listener, onLAN, runPTY)
}
