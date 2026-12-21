package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/signal"
	"strings"
	"time"
	"unicode/utf8"
)

const maxClipboardBytes = 1024 * 1024

func validClipboardText(text string) bool {
	return len(text) <= maxClipboardBytes && utf8.ValidString(text) && !strings.ContainsRune(text, 0)
}

type clipboardUpdate struct {
	number uint64
	text   string
}

func receiveText(r io.Reader) (clipboardUpdate, error) {
	var u clipboardUpdate
	var header [12]byte
	if _, err := io.ReadFull(r, header[:]); err != nil {
		return u, err
	}
	u.number = binary.BigEndian.Uint64(header[:8])
	n := binary.BigEndian.Uint32(header[8:])
	if n > maxClipboardBytes || u.number == 0 || u.number >= 1<<63 {
		return u, errors.New("剪贴板消息格式无效")
	}
	b := make([]byte, n)
	if _, err := io.ReadFull(r, b); err != nil {
		return u, err
	}
	u.text = string(b)
	if !validClipboardText(u.text) {
		return u, errors.New("剪贴板消息不是有效纯文本")
	}
	return u, nil
}

func sendText(w io.Writer, number uint64, text string) error {
	var header [12]byte
	binary.BigEndian.PutUint64(header[:8], number)
	binary.BigEndian.PutUint32(header[8:], uint32(len(text)))
	if n, err := w.Write(header[:]); err != nil {
		return err
	} else if n != len(header) {
		return io.ErrShortWrite
	}
	n, err := io.WriteString(w, text)
	if err == nil && n != len(text) {
		return io.ErrShortWrite
	}
	return err
}

type clipboardInput struct {
	word string
	time time.Time
}

type clipboardIO struct {
	read     func() (string, bool, error)
	write    func(string) error
	notice   func(string)
	revision func() (uint64, bool)
}

type clipboardBaseline struct {
	text              string
	hasText, observed bool
	number            uint64
	hasNumber         bool
}

func (c clipboardIO) currentRevision() (uint64, bool) {
	if c.revision == nil {
		return 0, false
	}
	return c.revision()
}

func (c clipboardIO) initialBaseline() clipboardBaseline {
	var b clipboardBaseline
	b.number, b.hasNumber = c.currentRevision()
	if !b.hasNumber {
		var err error
		b.text, b.hasText, err = c.read()
		b.observed = err == nil
	}
	return b
}

// On a revision-aware platform, a successful copy counts even when its bytes
// match the previous copy. An unchanged clipboard takes no text read at all.
func (b *clipboardBaseline) sample(c clipboardIO, explicit bool) (send bool, err error) {
	number, known := c.currentRevision()
	if !explicit && known && b.hasNumber && number == b.number {
		return false, nil
	}
	text, ok, err := c.read()
	if err != nil {
		return false, err
	}
	if known {
		after, available := c.currentRevision()
		if available && after != number {
			// Another app wrote while we read (or delayed rendering changed the
			// sequence). Retry instead of attributing this text to the wrong copy.
			return false, errors.New("读取期间剪贴板已更新")
		}
		known = available
	}
	changed := known && b.hasNumber && number != b.number ||
		b.observed && (b.hasText != ok || b.text != text)
	*b = clipboardBaseline{text: text, hasText: ok, observed: true, number: number, hasNumber: known}
	return explicit || changed, nil
}

// A single event loop owns the local baseline and the logical revision. If
// both computers copy at once, the host breaks a revision tie on both ends.
func syncClipboard(ctx context.Context, link io.ReadWriteCloser, host bool, commands <-chan clipboardInput,
	ticks <-chan time.Time, local clipboardIO) error {
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	defer link.Close()
	stopClose := context.AfterFunc(ctx, func() { link.Close() })
	defer stopClose()
	updates := make(chan clipboardUpdate)
	failures := make(chan error, 1)
	go func() {
		var previous uint64
		for {
			u, err := receiveText(link)
			if err == nil && u.number <= previous {
				err = errors.New("剪贴板消息顺序无效")
			}
			if err != nil {
				failures <- err
				return
			}
			previous = u.number
			select {
			case updates <- u:
			case <-ctx.Done():
				return
			}
		}
	}()

	baseline := local.initialBaseline()
	var revision uint64
	var lastFromHost bool
	started := time.Now()
	local.notice("READY")
	for {
		explicit := false
		select {
		case <-ctx.Done():
			return nil
		case err := <-failures:
			if ctx.Err() != nil || errors.Is(err, io.EOF) {
				return nil
			}
			return err
		case u := <-updates:
			if u.number < revision || (u.number == revision && lastFromHost) {
				continue
			}
			revision, lastFromHost = u.number, !host
			if err := local.write(u.text); err != nil {
				local.notice("WRITE_ERROR")
				continue
			}
			// The OS records the incoming write as a clipboard change too.
			// Consume its revision before polling again to avoid echoing it.
			number, known := local.currentRevision()
			baseline = clipboardBaseline{text: strings.ReplaceAll(u.text, "\r\n", "\n"), hasText: true,
				observed: true, number: number, hasNumber: known}
			local.notice("RECEIVED")
			continue
		case cmd, open := <-commands:
			if !open {
				return nil
			}
			if cmd.time.Before(started) || (cmd.word != "" && cmd.word != "send") {
				continue
			}
			explicit = true
		case <-ticks:
		}
		send, err := baseline.sample(local, explicit)
		if err != nil {
			if explicit {
				local.notice("READ_ERROR")
			}
			continue
		}
		if !send {
			continue
		}
		if !baseline.hasText || !validClipboardText(baseline.text) {
			if explicit {
				local.notice("NO_TEXT")
			}
			continue
		}
		revision++
		lastFromHost = host
		abort := time.AfterFunc(15*time.Second, func() { link.Close() })
		err = sendText(link, revision, baseline.text)
		abort.Stop()
		if err != nil {
			return err
		}
		local.notice("SENT")
	}
}

func runClipboard(host bool, address string, gui bool) error {
	if host && address == "" {
		ip, err := chooseLocal()
		if err != nil {
			return err
		}
		address = ip.String()
	}
	if !host && address == "" {
		fmt.Println("输入对方剪贴板窗口显示的局域网 IPv4 地址：")
		line, err := bufio.NewReader(os.Stdin).ReadString('\n')
		if err != nil {
			return err
		}
		address = strings.TrimSpace(line)
	}
	return clipboardSession(host, address, gui, os.Stdin, clipboardAuth{})
}

func readClipboardKey(input *bufio.Reader) ([]byte, error) {
	line, err := readGUISecret(input)
	defer clear(line)
	if err != nil || !validClipboardKey(line) {
		return nil, errors.New("未收到有效的桌面剪贴板凭据。")
	}
	// The line may alias input's buffer. The command scanner is allowed to
	// reuse that memory while the network handshake is still in progress.
	return bytes.Clone(line), nil
}

func runAttachedClipboard(host bool, address, peer string) error {
	auth := clipboardAuth{}
	if host {
		auth.peer = net.ParseIP(peer)
		if auth.peer.To4() == nil || !auth.peer.IsPrivate() {
			return errors.New("无效的桌面控制端地址。")
		}
	}
	// Reuse the reader so a command already buffered after CODE is not lost.
	input := bufio.NewReader(os.Stdin)
	key, err := readClipboardKey(input)
	defer clear(key)
	if err != nil {
		return err
	}
	auth.key = key
	return clipboardSession(host, address, true, input, auth)
}

func clipboardSession(host bool, address string, gui bool, input io.Reader, auth clipboardAuth) error {
	ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt)
	defer cancel()
	commands := make(chan clipboardInput, 8)
	go func() {
		defer cancel()
		scan := bufio.NewScanner(input)
		for scan.Scan() {
			word := strings.ToLower(strings.TrimSpace(scan.Text()))
			if word == "q" {
				return
			}
			select {
			case commands <- clipboardInput{word, time.Now()}:
			case <-ctx.Done():
				return
			}
		}
	}()
	if host && auth.key == nil {
		auth.confirm = func(wait context.Context, peer net.IP) bool {
			start := time.Now()
			if gui {
				fmt.Printf("REQUEST\t%s\n", peer)
			} else {
				fmt.Printf("允许 %s 双向同步随后复制的纯文本？输入 y 并回车允许，直接回车拒绝。\n", peer)
			}
			for {
				select {
				case <-wait.Done():
					return false
				case cmd := <-commands:
					if !cmd.time.Before(start) {
						return cmd.word == "y" || cmd.word == "yes"
					}
				}
			}
		}
	}
	pair, err := openClipboardPairContext(ctx, host, address, auth)
	if err != nil {
		if ctx.Err() != nil {
			return nil
		}
		return err
	}
	defer pair.Close()
	revisions, closeRevisions := openClipboardRevision(ctx)
	defer closeRevisions()
	tick := time.NewTicker(650 * time.Millisecond)
	defer tick.Stop()
	messages := map[string]string{
		"READY":       "已连接。此后复制的纯文本会自动同步。要发送剪贴板中已有的内容，请按 Enter。输入 q 并回车结束。",
		"RECEIVED":    "已收到文本，可在本机粘贴。",
		"SENT":        "文本已发送。",
		"READ_ERROR":  "暂时无法读取本机剪贴板。",
		"WRITE_ERROR": "暂时无法写入本机剪贴板，请对方重新发送。",
		"NO_TEXT":     "剪贴板中没有可发送的纯文本（上限 1 MiB）。",
	}
	return syncClipboard(ctx, pair, host, commands, tick.C, clipboardIO{read: readClipboardText, write: writeClipboardText, revision: revisions, notice: func(event string) {
		if gui {
			fmt.Println(event)
		} else {
			fmt.Println(messages[event])
		}
	}})
}
