package main

import (
	"bufio"
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"errors"
	"io"
	"math/big"
	"net"
	"unicode"
	"unicode/utf16"
	"unicode/utf8"

	"github.com/1Password/srp"
	"golang.org/x/crypto/argon2"
	"golang.org/x/crypto/ssh"
)

const pairingVersion = "LANT2"
const saltBytes = 16
const publicBytes = 3072 / 8

var pairingGroup = srp.KnownGroups[srp.RFC5054Group3072]
var errPairing = errors.New("终端配对失败，请核对被控端地址和配对码，并确认两端均使用新版。")

// Match the desktop control code's 8–64 UTF-16 units, including literal spaces.
func validatePairingCode(code []byte) error {
	units := 0
	for _, r := range string(code) {
		if unicode.IsControl(r) {
			return errors.New("终端配对码不能包含换行或控制字符。")
		}
		units += utf16.RuneLen(r)
	}
	if !utf8.Valid(code) || units < 8 || units > 64 || len(bytes.TrimSpace(code)) == 0 {
		return errors.New("终端配对码须为 8 至 64 个字符，且不能全为空格。")
	}
	return nil
}

// Windows launchers pass one UTF-8 line over an inherited anonymous pipe.
// Only remove the line ending. Leading/trailing spaces are part of the code.
func readGUISecret(input io.Reader) ([]byte, error) {
	line, err := bufio.NewReaderSize(input, 512).ReadSlice('\n')
	if err != nil {
		return nil, errors.New("未收到完整的终端配对码，请重新打开配对窗口。")
	}
	line = bytes.TrimPrefix(line, []byte{0xef, 0xbb, 0xbf})
	code, ok := bytes.CutPrefix(line, []byte("CODE "))
	if !ok {
		return nil, errors.New("终端配对窗口与程序版本不匹配。")
	}
	return bytes.TrimSuffix(code[:len(code)-1], []byte{'\r'}), nil
}

func passwordClient(code, salt []byte) *srp.SRP {
	digest := argon2.IDKey(code, salt, 2, 32*1024, 1, 32)
	defer clear(digest)
	return srp.NewSRPClient(pairingGroup, new(big.Int).SetBytes(digest), nil)
}

type terminalPairing struct {
	salt     [saltBytes]byte
	verifier *big.Int
	signer   ssh.Signer
}

func newTerminalPairing(code []byte) (*terminalPairing, error) {
	if err := validatePairingCode(code); err != nil {
		return nil, err
	}
	p := &terminalPairing{}
	if _, err := rand.Read(p.salt[:]); err != nil {
		return nil, err
	}
	var err error
	p.verifier, err = passwordClient(code, p.salt[:]).Verifier()
	if err != nil {
		return nil, err
	}
	_, private, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return nil, err
	}
	p.signer, err = ssh.NewSignerFromKey(private)
	return p, err
}

func readPairingVersion(r io.Reader) error {
	var header [len(pairingVersion)]byte
	if _, err := io.ReadFull(r, header[:]); err != nil {
		return err
	}
	if string(header[:]) != pairingVersion {
		return errPairing
	}
	return nil
}

func setPeerPublic(session *srp.SRP, wire []byte) error {
	peer := new(big.Int).SetBytes(wire)
	one := big.NewInt(1)
	if peer.Cmp(one) <= 0 || peer.Cmp(new(big.Int).Sub(pairingGroup.N(), one)) >= 0 {
		return errPairing
	}
	if err := session.SetOthersPublic(peer); err != nil {
		return errPairing
	}
	_, err := session.Key()
	return err
}

// Bind each fresh SRP exchange to the actual SSH host key. Only the one-use
// client proof is submitted to SSH, after verifying the server proof and pin.
func proofIdentity(key ssh.PublicKey) string {
	return pairingVersion + " terminal " + ssh.FingerprintSHA256(key)
}

func (p *terminalPairing) serverConfig(wire io.ReadWriter) (*ssh.ServerConfig, error) {
	if err := readPairingVersion(wire); err != nil {
		return nil, err
	}
	return p.serverConfigAfterVersion(wire)
}

func (p *terminalPairing) serverConfigAfterVersion(wire io.ReadWriter) (*ssh.ServerConfig, error) {
	if _, err := wire.Write(append([]byte(pairingVersion), p.salt[:]...)); err != nil {
		return nil, err
	}
	var clientPublic [publicBytes]byte
	if _, err := io.ReadFull(wire, clientPublic[:]); err != nil {
		return nil, err
	}
	session := srp.NewSRPServer(pairingGroup, p.verifier, nil)
	if err := setPeerPublic(session, clientPublic[:]); err != nil {
		return nil, err
	}
	hostKey := p.signer.PublicKey()
	proof, err := session.M(p.salt[:], proofIdentity(hostKey))
	if err != nil {
		return nil, err
	}
	reply := session.EphemeralPublic().FillBytes(make([]byte, publicBytes))
	rawKey := hostKey.(ssh.CryptoPublicKey).CryptoPublicKey().(ed25519.PublicKey)
	reply = append(reply, rawKey...)
	reply = append(reply, proof...)
	if _, err := wire.Write(reply); err != nil {
		return nil, err
	}
	cfg := &ssh.ServerConfig{MaxAuthTries: 1,
		PasswordCallback: func(meta ssh.ConnMetadata, encoded []byte) (*ssh.Permissions, error) {
			if meta.User() != "terminal" || len(encoded) != base64.RawStdEncoding.EncodedLen(sha256.Size) {
				return nil, errPairing
			}
			peerProof, err := base64.RawStdEncoding.Strict().DecodeString(string(encoded))
			if err != nil || !session.GoodClientProof(peerProof) {
				return nil, errPairing
			}
			return nil, nil
		},
	}
	cfg.AddHostKey(p.signer)
	return cfg, nil
}

func (p *terminalPairing) accept(raw net.Conn) (*ssh.ServerConn, <-chan ssh.NewChannel, <-chan *ssh.Request, error) {
	cfg, err := p.serverConfig(raw)
	if err != nil {
		return nil, nil, nil, err
	}
	return ssh.NewServerConn(raw, cfg)
}

func pairedClientConfig(wire io.ReadWriter, code []byte) (*ssh.ClientConfig, error) {
	return pairedClientConfigWithHeader(wire, code, pairingVersion)
}

func pairedClientConfigWithHeader(wire io.ReadWriter, code []byte, header string) (*ssh.ClientConfig, error) {
	if _, err := io.WriteString(wire, header); err != nil {
		return nil, err
	}
	if err := readPairingVersion(wire); err != nil {
		return nil, err
	}
	var salt [saltBytes]byte
	if _, err := io.ReadFull(wire, salt[:]); err != nil {
		return nil, err
	}
	session := passwordClient(code, salt[:])
	if _, err := wire.Write(session.EphemeralPublic().FillBytes(make([]byte, publicBytes))); err != nil {
		return nil, err
	}
	const keyEnd = publicBytes + ed25519.PublicKeySize
	var reply [keyEnd + sha256.Size]byte
	if _, err := io.ReadFull(wire, reply[:]); err != nil {
		return nil, err
	}
	if err := setPeerPublic(session, reply[:publicBytes]); err != nil {
		return nil, err
	}
	key, err := ssh.NewPublicKey(ed25519.PublicKey(reply[publicBytes:keyEnd]))
	if err != nil {
		return nil, err
	}
	if !session.GoodServerProof(salt[:], proofIdentity(key), reply[keyEnd:]) {
		return nil, errPairing
	}
	clientProof, err := session.ClientProof()
	if err != nil {
		return nil, err
	}
	return terminalClientConfig(key, base64.RawStdEncoding.EncodeToString(clientProof)), nil
}
