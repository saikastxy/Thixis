package main

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"net"
	"strings"
	"sync"
	"time"

	"golang.org/x/crypto/ssh"
)

const (
	clipboardPort    = 45835
	clipboardChannel = "landesk-clipboard-v1"
	clipboardCancel  = "landesk-clipboard-cancel-v1"
	clipboardVersion = "SSH-2.0-LanDesktop-Clipboard-1"
)

type clipboardConfirmation func(context.Context, net.IP, string) bool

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

func clipboardFingerprint(id []byte) string {
	// The SSH exchange hash covers both proposals, the server key and the
	// ephemeral key exchange. Compare the same 96 bits on both computers.
	hash := sha256.Sum256(append([]byte("LanDesktop clipboard pairing v1\x00"), id...))
	var groups []string
	for i := 0; i < 12; i += 2 {
		groups = append(groups, fmt.Sprintf("%X", hash[i:i+2]))
	}
	return strings.Join(groups, "-")
}

func openClipboardPair(host bool, address string, confirm clipboardConfirmation) (*clipboardLink, error) {
	return openClipboardPairContext(context.Background(), host, address, confirm)
}

func openClipboardPairContext(ctx context.Context, host bool, address string, confirm clipboardConfirmation) (*clipboardLink, error) {
	ip := net.ParseIP(address)
	var raw net.Conn
	var err error
	if host {
		if address == "" {
			ip, err = chooseLocal()
			if err != nil {
				return nil, err
			}
		}
		if _, err = lanInterface(ip); err != nil {
			return nil, err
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
		raw, err = listener.Accept()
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
	return pairClipboardSocket(ctx, raw, host, confirm, time.Minute, func() bool { return directPeer(local, peer) })
}

func clipboardSSH(raw net.Conn, host bool) (ssh.Conn, <-chan ssh.NewChannel, <-chan *ssh.Request, error) {
	cfg := ssh.Config{
		KeyExchanges: []string{ssh.KeyExchangeCurve25519},
		Ciphers:      []string{ssh.CipherAES256GCM},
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
		conn, channels, requests, err := ssh.NewServerConn(raw, server)
		if err != nil {
			return nil, nil, nil, err
		}
		return conn, channels, requests, nil
	}
	client := &ssh.ClientConfig{Config: cfg, User: clipboardChannel, ClientVersion: clipboardVersion,
		HostKeyAlgorithms: []string{ssh.KeyAlgoED25519},
		// Host identity is authenticated by comparing the live exchange hash
		// below, before either end can open a data channel.
		HostKeyCallback: func(_ string, _ net.Addr, key ssh.PublicKey) error {
			if key.Type() != ssh.KeyAlgoED25519 {
				return errors.New("无效的剪贴板主机密钥。")
			}
			return nil
		},
	}
	conn, channels, requests, err := ssh.NewClientConn(raw, raw.RemoteAddr().String(), client)
	if err == nil && string(conn.ServerVersion()) != clipboardVersion {
		conn.Close()
		return nil, nil, nil, errors.New("对方未运行局域网远程剪贴板。")
	}
	return conn, channels, requests, err
}

type clipboardStream struct {
	channel  ssh.Channel
	requests <-chan *ssh.Request
	err      error
}

func cancelClipboardPair(raw net.Conn, conn ssh.Conn, reason byte) {
	// Wait briefly for the peer to see the reason before closing the TCP
	// stream. A simultaneous cancellation or a disconnected peer is bounded.
	raw.SetDeadline(time.Now().Add(time.Second))
	conn.SendRequest(clipboardCancel, true, []byte{reason})
}

func pairClipboardSocket(ctx context.Context, raw net.Conn, host bool, confirm clipboardConfirmation,
	timeout time.Duration, onLAN func() bool) (link *clipboardLink, err error) {
	defer func() {
		if link == nil {
			raw.Close()
		}
	}()
	if !onLAN() {
		return nil, errors.New("剪贴板仅允许所选网卡的直连局域网设备。")
	}
	interrupt := context.AfterFunc(ctx, func() { raw.Close() })
	defer interrupt()
	if err := raw.SetDeadline(time.Now().Add(8 * time.Second)); err != nil {
		return nil, err
	}
	conn, channels, requests, err := clipboardSSH(raw, host)
	if err != nil {
		return nil, fmt.Errorf("剪贴板握手失败，请在两端重新连接：%w", err)
	}
	peer := raw.RemoteAddr().(*net.TCPAddr).IP
	if err = raw.SetDeadline(time.Now().Add(timeout + time.Second)); err != nil {
		return nil, err
	}
	prompt, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	decision := make(chan bool, 1)
	go func() { decision <- confirm(prompt, peer, clipboardFingerprint(conn.SessionID())) }()

	var offered ssh.NewChannel
	var stream clipboardStream
	opened := make(chan clipboardStream, 1)
	approved := false
	for stream.channel == nil {
		select {
		case <-prompt.Done():
			cancelClipboardPair(raw, conn, 1)
			return nil, errors.New("剪贴板配对已取消或确认超时。")
		case yes := <-decision:
			if !yes || prompt.Err() != nil {
				reason := byte(0)
				if prompt.Err() != nil {
					reason = 1
				}
				cancelClipboardPair(raw, conn, reason)
				return nil, errors.New("本机已拒绝或取消剪贴板连接。")
			}
			approved = true
			if !host {
				// Opening the channel is the client's affirmative decision. SSH
				// cannot send channel data until the server explicitly accepts.
				go func() {
					ch, reqs, err := conn.OpenChannel(clipboardChannel, nil)
					opened <- clipboardStream{ch, reqs, err}
				}()
			}
		case req, ok := <-requests:
			if !ok {
				return nil, errors.New("对方已结束剪贴板配对。")
			}
			if req.Type == clipboardCancel && len(req.Payload) == 1 && req.Payload[0] <= 1 {
				req.Reply(true, nil)
				if req.Payload[0] == 1 {
					return nil, errors.New("对方已取消或确认超时。")
				}
				return nil, errors.New("对方已拒绝剪贴板连接。")
			}
			req.Reply(false, nil)
		case ch, ok := <-channels:
			if !ok {
				return nil, errors.New("对方已结束剪贴板配对。")
			}
			if !host || offered != nil || ch.ChannelType() != clipboardChannel || len(ch.ExtraData()) != 0 {
				ch.Reject(ssh.Prohibited, "only one clipboard channel is allowed")
				return nil, errors.New("对方请求的通道不是独立剪贴板。请重新配对。")
			}
			offered = ch
		case stream = <-opened:
			if stream.err != nil {
				return nil, fmt.Errorf("对方未接入剪贴板：%w", stream.err)
			}
		}
		if host && approved && offered != nil {
			if !onLAN() || prompt.Err() != nil {
				return nil, errors.New("剪贴板配对已失效。")
			}
			stream.channel, stream.requests, err = offered.Accept()
			if err != nil {
				return nil, err
			}
		}
	}
	if !onLAN() || prompt.Err() != nil {
		return nil, errors.New("剪贴板配对已失效。")
	}
	if err = raw.SetDeadline(time.Time{}); err != nil {
		return nil, err
	}
	link = &clipboardLink{ReadWriter: stream.channel, Peer: peer, conn: conn}
	go ssh.DiscardRequests(stream.requests)
	go ssh.DiscardRequests(requests)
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
