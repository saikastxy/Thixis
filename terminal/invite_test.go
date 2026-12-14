package main

import (
	"crypto/ed25519"
	"crypto/rand"
	"encoding/base64"
	"net"
	"strings"
	"testing"

	"golang.org/x/crypto/ssh"
)

func testInviteKey(t *testing.T) ssh.PublicKey {
	t.Helper()
	pub, _, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	key, err := ssh.NewPublicKey(pub)
	if err != nil {
		t.Fatal(err)
	}
	return key
}

func encodeInvite(ip net.IP, key ssh.PublicKey, password []byte) string {
	public := key.(ssh.CryptoPublicKey).CryptoPublicKey().(ed25519.PublicKey)
	data := append([]byte{}, ip.To4()...)
	data = append(data, public...)
	data = append(data, password...)
	return invitePrefix + base64.RawURLEncoding.EncodeToString(data)
}

func TestInvitationPinsHostAndCredential(t *testing.T) {
	key := testInviteKey(t)
	password := make([]byte, 16)
	rand.Read(password)
	value := encodeInvite(net.IPv4(192, 168, 1, 12), key, password)
	parsed, err := parseInvite(value)
	if err != nil || parsed.ip.String() != "192.168.1.12" || string(parsed.key.Marshal()) != string(key.Marshal()) || parsed.password != base64.RawURLEncoding.EncodeToString(password) {
		t.Fatal("invitation did not preserve the endpoint, pinned key and credential")
	}
	ip, config, err := terminalTarget("", []byte(value), false)
	if err != nil || !ip.Equal(parsed.ip) || config == nil || config.HostKeyCallback("", nil, key) != nil ||
		config.HostKeyCallback("", nil, testInviteKey(t)) == nil {
		t.Fatal("pasting a legacy invitation must retain its address and pin")
	}
	if _, _, err := terminalTarget("192.168.1.13", []byte(value), false); err == nil {
		t.Fatal("legacy invitation overrode the selected desktop")
	}
	for _, invalid := range []string{value[1:], value + "x", strings.Replace(value, "LANT1", "LANT2", 1), encodeInvite(net.IPv4(8, 8, 8, 8), key, password)} {
		if _, err := parseInvite(invalid); err == nil {
			t.Fatal("invalid invitation accepted")
		}
	}
}

func TestLANHostBounds(t *testing.T) {
	_, subnet, _ := net.ParseCIDR("192.168.1.0/24")
	for ip, want := range map[string]bool{"192.168.1.0": false, "192.168.1.255": false, "192.168.1.42": true, "172.16.0.12": false, "127.0.0.1": false} {
		if usableHost(subnet, net.ParseIP(ip)) != want {
			t.Error(ip)
		}
	}
}
