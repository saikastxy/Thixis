package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"strings"
	"time"
)

func macPasteboardCommand(ctx context.Context, path string, args ...string) *exec.Cmd {
	cmd := exec.CommandContext(ctx, path, args...)
	cmd.Env = append(os.Environ(), "LANG=en_US.UTF-8", "LC_ALL=en_US.UTF-8")
	cmd.WaitDelay = 200 * time.Millisecond
	return cmd
}

// pbpaste -Prefer txt can fall back to RTF or EPS, and returns no bytes for
// both a missing text type and an empty string. Query the explicit pasteboard
// type in those cases. The leading 'T' distinguishes an empty text item.
const readExplicitText = `function run() {
    ObjC.import('AppKit');
    var p = $.NSPasteboard.generalPasteboard;
    var version = p.changeCount;
    if (!ObjC.unwrap(p.availableTypeFromArray([$.NSPasteboardTypeString]))) return;
    var data = p.dataForType($.NSPasteboardTypeString);
    if (data.length > %d || p.changeCount !== version) return;
    return 'T' + ObjC.unwrap(data.base64EncodedStringWithOptions(0));
}`

// pbcopy guesses the type of an RTF or EPS header. Use the native text
// type explicitly when a user copies source code starting with that header.
const writeExplicitText = `function run() {
    ObjC.import('AppKit');
    var data = $.NSFileHandle.fileHandleWithStandardInput.readDataToEndOfFile;
    var value = $.NSString.alloc.initWithDataEncoding(data, $.NSUTF8StringEncoding);
    var p = $.NSPasteboard.generalPasteboard;
    p.clearContents;
    if (!p.setStringForType(value, $.NSPasteboardTypeString)) throw Error('pasteboard write failed');
}`

func ambiguousPaste(data []byte) bool {
	header := bytes.TrimSpace(bytes.TrimPrefix(data, []byte{0xef, 0xbb, 0xbf}))
	return len(data) == 0 || bytes.HasPrefix(header, []byte("{\\rtf")) || bytes.HasPrefix(header, []byte("%!"))
}

func readPasteCommand(ctx context.Context, limit int, path string, args ...string) ([]byte, bool, error) {
	cmd := macPasteboardCommand(ctx, path, args...)
	output, err := cmd.StdoutPipe()
	if err != nil {
		return nil, false, err
	}
	if err := cmd.Start(); err != nil {
		output.Close()
		return nil, false, err
	}
	data, readErr := io.ReadAll(io.LimitReader(output, int64(limit)+1))
	output.Close()
	oversized := len(data) > limit
	if oversized || readErr != nil {
		_ = cmd.Process.Kill()
	}
	waitErr := cmd.Wait()
	if ctx.Err() != nil {
		return nil, false, ctx.Err()
	}
	if oversized {
		return nil, false, nil
	}
	if readErr != nil {
		return nil, false, readErr
	}
	if waitErr != nil {
		return nil, false, waitErr
	}
	return data, true, nil
}

func readClipboardText() (string, bool, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	// CRLF input can shrink by half on normalization.
	const rawLimit = 2 * maxClipboardBytes
	data, ok, err := readPasteCommand(ctx, rawLimit, "/usr/bin/pbpaste", "-Prefer", "txt")
	if !ok || err != nil {
		return "", false, err
	}
	if ambiguousPaste(data) {
		encodedLimit := base64.StdEncoding.EncodedLen(rawLimit) + 3 // marker and osascript's line ending
		data, ok, err = readPasteCommand(ctx, encodedLimit, "/usr/bin/osascript", "-l", "JavaScript", "-e",
			fmt.Sprintf(readExplicitText, rawLimit))
		if !ok || err != nil {
			return "", false, err
		}
		data = bytes.TrimSpace(data)
		if len(data) == 0 || data[0] != 'T' {
			return "", false, nil
		}
		data, err = base64.StdEncoding.DecodeString(string(data[1:]))
		if err != nil {
			return "", false, err
		}
	}
	text := strings.ReplaceAll(string(data), "\r\n", "\n")
	if !validClipboardText(text) {
		return "", false, nil
	}
	return text, true, nil
}

func writeClipboardText(text string) error {
	text = strings.ReplaceAll(text, "\r\n", "\n")
	if !validClipboardText(text) {
		return errors.New("剪贴板文字格式或长度无效")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	cmd := macPasteboardCommand(ctx, "/usr/bin/pbcopy")
	if ambiguousPaste([]byte(text)) {
		cmd = macPasteboardCommand(ctx, "/usr/bin/osascript", "-l", "JavaScript", "-e", writeExplicitText)
	}
	cmd.Stdin = strings.NewReader(text)
	return cmd.Run()
}
