package main

import (
	"crypto/ed25519"
	"encoding/base64"
	"errors"
	"net"
	"strings"

	"golang.org/x/crypto/ssh"
)

const terminalPort = 45834
const invitePrefix = "LANT1-"

// Read invitations from hosts that predate password pairing.
type invitation struct {
	ip       net.IP
	key      ssh.PublicKey
	password string
}

func parseInvite(value string) (invitation, error) {
	var result invitation
	encoded, ok := strings.CutPrefix(strings.TrimSpace(value), invitePrefix)
	const size = net.IPv4len + ed25519.PublicKeySize + 16
	invalid := errors.New("邀请格式无效，请复制被控端显示的完整终端邀请。")
	if !ok || len(encoded) != base64.RawURLEncoding.EncodedLen(size) {
		return result, invalid
	}
	data, err := base64.RawURLEncoding.Strict().DecodeString(encoded)
	if err != nil || len(data) != size {
		return result, invalid
	}
	result.ip = net.IP(data[:4])
	if !result.ip.IsPrivate() {
		return result, invalid
	}
	result.key, err = ssh.NewPublicKey(ed25519.PublicKey(data[4:36]))
	result.password = base64.RawURLEncoding.EncodeToString(data[36:])
	return result, err
}
