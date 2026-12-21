package main

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net"
	"sync"
	"time"

	"golang.org/x/crypto/ssh"
)

const (
	clipboardPort    = 45835
	clipboardChannel = "landesk-clipboard-v2"
	clipboardVersion = "SSH-2.0-LanDesktop-Clipboard-2"
)

// A desktop activation supplies both a fresh key and (on the host) the
// authenticated controller's IP. A standalone host requires local consent.
type clipboardAuth struct {
	key     []byte
	peer    net.IP
	confirm func(context.Context, net.IP) bool
}

type clipboardLink struct {
	io.ReadWriter
	Peer net.IP
	conn ssh.Conn
	once sync.Once
}

func (l *clipboardLink) Close() error {
	var err error
	l.once.Do(func() { err = l.conn.Close() })
	return err
}

func openClipboardPairContext(ctx context.Context, host bool, address string, auth clipboardAuth) (*clipboardLink, error) {
	ip := net.ParseIP(address)
	var raw net.Conn
	var err error
	if host {
		if _, err = lanInterface(ip); err != nil {
			return nil, err
		}
		if auth.key != nil && !directPeer(ip, auth.peer) {
			return nil, errors.New("桌面控制端不在所选网卡的直连局域网内。")
		}
		listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: ip, Port: clipboardPort})
		if err != nil {
			return nil, err
		}
		defer listener.Close()
		stopListen := context.AfterFunc(ctx, func() { listener.Close() })
		defer stopListen()
		if err = listener.SetDeadline(time.Now().Add(time.Minute)); err != nil {
			return nil, err
		}
		fmt.Printf("等待剪贴板连接：%s\n", listener.Addr())
		for {
			raw, err = listener.Accept()
			if err != nil || auth.key == nil || auth.peer.Equal(raw.RemoteAddr().(*net.TCPAddr).IP) {
				break
			}
			raw.Close() // Unrelated devices cannot consume the desktop activation.
		}
		listener.Close() // Only one connection can use this activation.
		if err != nil {
			if ctx.Err() != nil {
				return nil, ctx.Err()
			}
			if e, ok := err.(net.Error); ok && e.Timeout() {
				return nil, errors.New("等待剪贴板连接已超时。")
			}
			return nil, err
		}
	} else {
		if ip == nil || ip.To4() == nil || !ip.IsPrivate() {
			return nil, errors.New("请输入对方的局域网 IPv4 地址。")
		}
		nic, err := peerAdapter(nil, ip)
		if err != nil {
			return nil, err
		}
		dialer := net.Dialer{Timeout: 8 * time.Second, LocalAddr: &net.TCPAddr{IP: nic.network.IP}}
		raw, err = dialer.DialContext(ctx, "tcp4", (&net.TCPAddr{IP: ip, Port: clipboardPort}).String())
		if err != nil {
			return nil, err
		}
	}
	local := raw.LocalAddr().(*net.TCPAddr).IP
	peer := raw.RemoteAddr().(*net.TCPAddr).IP
	return pairClipboardSocket(ctx, raw, host, auth, time.Minute, func() bool { return directPeer(local, peer) })
}

func clipboardSSH(raw net.Conn, host bool, secret []byte) (ssh.Conn, <-chan ssh.NewChannel, <-chan *ssh.Request, error) {
	cfg := ssh.Config{
		KeyExchanges: []string{ssh.KeyExchangeCurve25519},
		Ciphers:      []string{ssh.CipherAES256GCM},
	}
	if secret != nil {
		// Only reuse the authenticated transport. The sole channel below
		// carries clipboard frames and never accepts shell or exec requests.
		if host {
			pairing, err := newTerminalPairing(secret)
			if err != nil {
				return nil, nil, nil, err
			}
			server, err := pairing.serverConfig(raw)
			if err != nil {
				return nil, nil, nil, err
			}
			server.Config, server.ServerVersion = cfg, clipboardVersion
			return ssh.NewServerConn(raw, server)
		}
		client, err := pairedClientConfig(raw, secret)
		if err != nil {
			return nil, nil, nil, err
		}
		client.Config, client.ClientVersion = cfg, clipboardVersion
		return ssh.NewClientConn(raw, raw.RemoteAddr().String(), client)
	}
	if host {
		_, private, err := ed25519.GenerateKey(rand.Reader)
		if err != nil {
			return nil, nil, nil, err
		}
		key, err := ssh.NewSignerFromKey(private)
		if err != nil {
			return nil, nil, nil, err
		}
		server := &ssh.ServerConfig{Config: cfg, ServerVersion: clipboardVersion, NoClientAuth: true,
			NoClientAuthCallback: func(c ssh.ConnMetadata) (*ssh.Permissions, error) {
				if c.User() != clipboardChannel || string(c.ClientVersion()) != clipboardVersion {
					return nil, errors.New("请使用局域网远程剪贴板连接。")
				}
				return nil, nil
			},
		}
		server.AddHostKey(key)
		return ssh.NewServerConn(raw, server)
	}
	client := &ssh.ClientConfig{Config: cfg, User: clipboardChannel, ClientVersion: clipboardVersion,
		HostKeyAlgorithms: []string{ssh.KeyAlgoED25519},
		// Standalone mode relies on a trusted LAN and the chosen address.
		// Its ephemeral host key encrypts traffic but is not a pinned identity.
		HostKeyCallback: func(_ string, _ net.Addr, key ssh.PublicKey) error {
			if key.Type() != ssh.KeyAlgoED25519 {
				return errors.New("无效的剪贴板主机密钥。")
			}
			return nil
		},
	}
	return ssh.NewClientConn(raw, raw.RemoteAddr().String(), client)
}

func validClipboardKey(secret []byte) bool {
	if len(secret) != base64.StdEncoding.EncodedLen(32) {
		return false
	}
	var decoded [33]byte
	defer clear(decoded[:])
	n, err := base64.StdEncoding.Strict().Decode(decoded[:], secret)
	return err == nil && n == 32
}

func acceptClipboard(ctx context.Context, channels <-chan ssh.NewChannel, peer net.IP,
	auth clipboardAuth, onLAN func() bool) (ssh.Channel, <-chan *ssh.Request, error) {
	var request ssh.NewChannel
	select {
	case <-ctx.Done():
		return nil, nil, ctx.Err()
	case request = <-channels:
		if request == nil {
			return nil, nil, errors.New("对方已结束剪贴板连接。")
		}
	}
	if request.ChannelType() != clipboardChannel || len(request.ExtraData()) != 0 {
		request.Reject(ssh.Prohibited, "only a clipboard channel is allowed")
		return nil, nil, errors.New("对方请求的通道不是剪贴板。")
	}
	if auth.key == nil {
		decision := make(chan bool, 1)
		go func() { decision <- auth.confirm(ctx, peer) }()
		approved := false
		select {
		case <-ctx.Done():
		case approved = <-decision:
		case <-channels:
			return nil, nil, errors.New("对方已断开或请求了额外的通道。")
		}
		if !approved || ctx.Err() != nil {
			request.Reject(ssh.Prohibited, "clipboard request declined")
			return nil, nil, errors.New("本机已拒绝或确认超时。")
		}
	}
	if !onLAN() || ctx.Err() != nil {
		return nil, nil, errors.New("剪贴板连接已失效。")
	}
	return request.Accept()
}

func pairClipboardSocket(ctx context.Context, raw net.Conn, host bool, auth clipboardAuth,
	timeout time.Duration, onLAN func() bool) (link *clipboardLink, err error) {
	defer func() {
		if link == nil {
			raw.Close()
		}
	}()
	peer := raw.RemoteAddr().(*net.TCPAddr).IP
	if !onLAN() || host && auth.key != nil && !auth.peer.Equal(peer) {
		return nil, errors.New("剪贴板仅允许所选网卡的直连局域网设备。")
	}
	if auth.key != nil && !validClipboardKey(auth.key) || host && auth.key == nil && auth.confirm == nil {
		return nil, errors.New("缺少有效的剪贴板授权。")
	}
	interrupt := context.AfterFunc(ctx, func() { raw.Close() })
	defer interrupt()
	if err := raw.SetDeadline(time.Now().Add(8 * time.Second)); err != nil {
		return nil, err
	}
	conn, channels, requests, err := clipboardSSH(raw, host, auth.key)
	clear(auth.key)
	if err != nil {
		return nil, errors.New("剪贴板验证失败，请确认两端使用相同版本与连接方式。")
	}
	if string(conn.ServerVersion()) != clipboardVersion || string(conn.ClientVersion()) != clipboardVersion {
		return nil, errors.New("剪贴板版本不匹配，请更新两端。")
	}
	go ssh.DiscardRequests(requests)
	if err = raw.SetDeadline(time.Now().Add(timeout + 2*time.Second)); err != nil {
		return nil, err
	}
	var stream ssh.Channel
	var streamRequests <-chan *ssh.Request
	if host {
		wait, cancel := context.WithTimeout(ctx, timeout)
		defer cancel()
		stream, streamRequests, err = acceptClipboard(wait, channels, peer, auth, onLAN)
	} else {
		stream, streamRequests, err = conn.OpenChannel(clipboardChannel, nil)
		if err != nil {
			return nil, errors.New("对方拒绝、已断开或剪贴板连接超时。")
		}
	}
	if err != nil {
		return nil, err
	}
	if !onLAN() || ctx.Err() != nil {
		return nil, errors.New("剪贴板连接已失效。")
	}
	if err = raw.SetDeadline(time.Time{}); err != nil {
		return nil, err
	}
	link = &clipboardLink{ReadWriter: stream, Peer: peer, conn: conn}
	go ssh.DiscardRequests(streamRequests)
	go func() {
		for ch := range channels {
			ch.Reject(ssh.Prohibited, "only one clipboard channel is allowed")
		}
	}()
	gone := make(chan struct{})
	go func() { conn.Wait(); close(gone) }()
	go func(l *clipboardLink) {
		ticker := time.NewTicker(3 * time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-gone:
				return
			case <-ctx.Done():
				l.Close()
				return
			case <-ticker.C:
				if !onLAN() {
					l.Close()
					return
				}
			}
		}
	}(link)
	return link, nil
}
