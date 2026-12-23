package main

import (
	"bytes"
	"context"
	"io"
	"net"
	"os"
	"os/exec"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"testing"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/sys/windows"
	"golang.org/x/term"
)

func TestWindowsPairingDialogConsole(t *testing.T) {
	const child = "LAN_TERMINAL_TEST_GUI_PIPE"
	if os.Getenv(child) == "1" {
		code, err := readGUISecret(os.Stdin)
		if err != nil || string(code) != fixtureCode {
			t.Fatal("GUI pipe lost the pasted code")
		}
		if err := openClientConsole(); err != nil {
			t.Fatal(err)
		}
		input := int(os.Stdin.Fd())
		if !term.IsTerminal(input) || !term.IsTerminal(int(os.Stdout.Fd())) {
			t.Fatal("shell handles still point to the credential pipe")
		}
		state, err := term.MakeRaw(input)
		if err != nil {
			t.Fatal(err)
		}
		term.Restore(input, state)
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestWindowsPairingDialogConsole$")
	cmd.Env = append(os.Environ(), child+"=1")
	cmd.Stdin = strings.NewReader("CODE " + fixtureCode + "\n")
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: windows.CREATE_NO_WINDOW, HideWindow: true}
	if message, err := cmd.CombinedOutput(); err != nil {
		t.Fatalf("GUI console launch: %v %s", err, message)
	}
}

func TestWindowsPairedPowerShell(t *testing.T) {
	address, _ := testHost(t, runPTY)
	client, err := testConnect(t, address, fixtureCode)
	if err != nil {
		t.Fatal(err)
	}
	session, err := client.NewSession()
	if err != nil {
		t.Fatal(err)
	}
	defer session.Close()
	var output bytes.Buffer
	input, err := session.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	defer input.Close()
	session.Stdout = &output
	if err := session.RequestPty("xterm", 24, 80, nil); err != nil {
		t.Fatal(err)
	}
	if err := session.Shell(); err != nil {
		t.Fatal(err)
	}
	if _, err := io.WriteString(input, "Write-Output ('LAN-' + 'PAIRED'); exit 17\r"); err != nil {
		t.Fatal(err)
	}
	err = session.Wait()
	status, ok := err.(*ssh.ExitError)
	if !ok || status.ExitStatus() != 17 || !strings.Contains(output.String(), "LAN-PAIRED") {
		t.Fatalf("paired PowerShell exit=%v output=%q", err, output.String())
	}
}

func TestWindowsSharedPowerShellHangup(t *testing.T) {
	ctx, stop := context.WithCancel(context.Background())
	var grants desktopGrants
	address := testServiceListener(t, ctx, stop, terminalService{shared: &grants, log: io.Discard}, runPTY)
	key := desktopTestKey(5)
	if !grants.add(ctx, "shell", net.ParseIP("127.0.0.1"), []byte(key)) {
		t.Fatal("grant creation failed")
	}
	client, err := testClient(t, address, key, attachedClientConfig)
	if err != nil {
		t.Fatal(err)
	}
	session, err := client.NewSession()
	if err != nil {
		t.Fatal(err)
	}
	defer session.Close()
	output := &consoleTestChannel{updated: make(chan struct{}, 1)}
	session.Stdout = output
	input, err := session.StdinPipe()
	if err != nil {
		t.Fatal(err)
	}
	defer input.Close()
	if err := session.RequestPty("xterm", 24, 80, nil); err != nil {
		t.Fatal(err)
	}
	if err := session.Shell(); err != nil {
		t.Fatal(err)
	}
	if _, err := io.WriteString(input, "Write-Output ('SHARED-' + 'READY')\r"); err != nil {
		t.Fatal(err)
	}
	timeout := time.After(20 * time.Second)
	for !strings.Contains(output.outputText(), "SHARED-READY") {
		select {
		case <-output.updated:
		case <-timeout:
			t.Fatalf("no shell output before revocation: %q", output.outputText())
		}
	}
	if !grants.remove("shell") {
		t.Fatal("grant disappeared")
	}
	checkHangup(t, session)
}

// Local in-memory SSH channel for exercising the real Windows console
// without opening a network listener or using the host's console handles.
type consoleTestChannel struct {
	*io.PipeReader
	mu      sync.Mutex
	output  bytes.Buffer
	updated chan struct{}
}

func (c *consoleTestChannel) Write(p []byte) (int, error) {
	c.mu.Lock()
	n, err := c.output.Write(p)
	c.mu.Unlock()
	select {
	case c.updated <- struct{}{}:
	default:
	}
	return n, err
}

func (c *consoleTestChannel) outputText() string {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.output.String()
}

func (*consoleTestChannel) CloseWrite() error { return nil }
func (*consoleTestChannel) SendRequest(string, bool, []byte) (bool, error) {
	return false, nil
}
func (c *consoleTestChannel) Stderr() io.ReadWriter { return c }

func TestWindowsPTYResizeOutputAndExit(t *testing.T) {
	reader, writer := io.Pipe()
	defer reader.Close()
	defer writer.Close()
	ch := &consoleTestChannel{PipeReader: reader, updated: make(chan struct{}, 1)}
	done := make(chan struct{})
	defer close(done)
	resizes := make(chan terminalSize, 1)
	resizes <- terminalSize{132, 43}
	type result struct {
		code uint32
		err  error
	}
	ended := make(chan result, 1)
	go func() {
		code, err := runPTY(ch, terminalSize{80, 24}, resizes, done)
		ended <- result{code, err}
	}()
	go io.WriteString(writer, "Write-Output ('LAN-PTY-' + $Host.UI.RawUI.WindowSize.Width + 'x' + $Host.UI.RawUI.WindowSize.Height); exit 17\r")
	select {
	case r := <-ended:
		if r.err != nil || r.code != 17 || !strings.Contains(ch.outputText(), "LAN-PTY-132x43") {
			t.Fatalf("exit=%d err=%v output=%q", r.code, r.err, ch.outputText())
		}
	case <-time.After(25 * time.Second):
		t.Fatalf("console did not exit: %q", ch.outputText())
	}
}

func TestWindowsPTYDisconnectEndsChild(t *testing.T) {
	reader, writer := io.Pipe()
	defer reader.Close()
	defer writer.Close()
	ch := &consoleTestChannel{PipeReader: reader, updated: make(chan struct{}, 1)}
	done := make(chan struct{})
	var stop sync.Once
	defer stop.Do(func() { close(done) })
	ended := make(chan error, 1)
	go func() {
		_, err := runPTY(ch, terminalSize{135, 35}, nil, done)
		ended <- err
	}()
	go io.WriteString(writer, "$p=Start-Process (Join-Path $PSHOME 'powershell.exe') -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 45' -WindowStyle Hidden -PassThru; Write-Output ('LAN-CHILD-' + $p.Id)\r")
	pattern := regexp.MustCompile(`LAN-CHILD-([0-9]+)[^0-9]`)
	timeout := time.After(25 * time.Second)
	var pid uint64
	for pid == 0 {
		select {
		case <-ch.updated:
			match := pattern.FindStringSubmatch(ch.outputText())
			if match != nil {
				pid, _ = strconv.ParseUint(match[1], 10, 32)
			}
		case err := <-ended:
			t.Fatalf("console exited before child: %v", err)
		case <-timeout:
			t.Fatalf("no child process ID: %q", ch.outputText())
		}
	}
	child, err := windows.OpenProcess(windows.SYNCHRONIZE|windows.PROCESS_TERMINATE, false, uint32(pid))
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(child)
	defer windows.TerminateProcess(child, 1)
	stop.Do(func() { close(done) })
	select {
	case err := <-ended:
		if err == nil {
			t.Error("disconnect reported a normal shell exit")
		}
	case <-time.After(10 * time.Second):
		t.Fatal("shell outlived disconnect")
	}
	if state, err := windows.WaitForSingleObject(child, 5000); err != nil || state != windows.WAIT_OBJECT_0 {
		t.Fatalf("child outlived shell: state=%d err=%v", state, err)
	}
}
