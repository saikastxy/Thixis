package main

import (
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"time"
	"unsafe"

	"golang.org/x/crypto/ssh"
	"golang.org/x/sys/windows"
)

// ConPTY requires synchronous pipes. Only the two application ends are
// wrapped as Go files; CreatePseudoConsole duplicates the other two handles.
func consolePipe() (*os.File, *os.File, error) {
	var read, write windows.Handle
	if err := windows.CreatePipe(&read, &write, nil, 0); err != nil {
		return nil, nil, err
	}
	return os.NewFile(uintptr(read), "ConPTY reader"), os.NewFile(uintptr(write), "ConPTY writer"), nil
}

func consoleCoord(size terminalSize) windows.Coord {
	return windows.Coord{X: int16(size.cols), Y: int16(size.rows)}
}

// The shell starts suspended so it cannot create children before joining
// the job. Closing the last job handle also ends background child processes.
func startConsoleShell(console, job windows.Handle) (windows.ProcessInformation, error) {
	var process windows.ProcessInformation
	attrs, err := windows.NewProcThreadAttributeList(1)
	if err != nil {
		return process, err
	}
	defer attrs.Delete()
	// The PSEUDOCONSOLE attribute takes the HPCON value itself, unlike
	// attributes whose value is the address of a handle or structure.
	value := *(*unsafe.Pointer)(unsafe.Pointer(&console))
	if err := attrs.Update(windows.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, value, unsafe.Sizeof(console)); err != nil {
		return process, err
	}
	system, err := windows.GetSystemDirectory()
	if err != nil {
		return process, err
	}
	path := filepath.Join(system, "WindowsPowerShell", "v1.0", "powershell.exe")
	app, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return process, err
	}
	command, err := windows.UTF16PtrFromString(windows.ComposeCommandLine([]string{path, "-NoLogo"}))
	if err != nil {
		return process, err
	}
	home, err := os.UserHomeDir()
	if err != nil {
		return process, err
	}
	cwd, err := windows.UTF16PtrFromString(home)
	if err != nil {
		return process, err
	}
	var startup windows.StartupInfoEx
	startup.Cb = uint32(unsafe.Sizeof(startup))
	// Empty standard handles let the attached console supply its own. An
	// implicit inheritance can otherwise reuse the host's redirected I/O.
	startup.Flags = windows.STARTF_USESTDHANDLES
	startup.ProcThreadAttributeList = attrs.List()
	flags := uint32(windows.EXTENDED_STARTUPINFO_PRESENT | windows.CREATE_SUSPENDED)
	if err := windows.CreateProcess(app, command, nil, nil, false, flags, nil, cwd, &startup.StartupInfo, &process); err != nil {
		return process, err
	}
	defer windows.CloseHandle(process.Thread)
	if err = windows.AssignProcessToJobObject(job, process.Process); err == nil {
		_, err = windows.ResumeThread(process.Thread)
	}
	if err != nil {
		windows.TerminateProcess(process.Process, 1)
		windows.WaitForSingleObject(process.Process, windows.INFINITE)
		windows.CloseHandle(process.Process)
	}
	return process, err
}

func runPTY(channel ssh.Channel, size terminalSize, resizes <-chan terminalSize, done <-chan struct{}) (uint32, error) {
	if err := windows.NewLazySystemDLL("kernel32.dll").NewProc("CreatePseudoConsole").Find(); err != nil {
		return 1, errors.New("交互终端需要 Windows 10 1809 或更新版本")
	}
	job, err := windows.CreateJobObject(nil, nil)
	if err != nil {
		return 1, err
	}
	defer windows.CloseHandle(job)
	var limits windows.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
	limits.BasicLimitInformation.LimitFlags = windows.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
	if _, err := windows.SetInformationJobObject(job, windows.JobObjectExtendedLimitInformation,
		uintptr(unsafe.Pointer(&limits)), uint32(unsafe.Sizeof(limits))); err != nil {
		return 1, err
	}
	consoleIn, input, err := consolePipe()
	if err != nil {
		return 1, err
	}
	defer input.Close()
	output, consoleOut, err := consolePipe()
	if err != nil {
		consoleIn.Close()
		return 1, err
	}
	var console windows.Handle
	err = windows.CreatePseudoConsole(consoleCoord(size), windows.Handle(consoleIn.Fd()), windows.Handle(consoleOut.Fd()), 0, &console)
	consoleIn.Close()
	consoleOut.Close()
	if err != nil {
		output.Close()
		return 1, fmt.Errorf("启动 ConPTY: %w", err)
	}
	outputDone := make(chan struct{})
	go func() {
		// ClosePseudoConsole can wait for this pipe to be drained, including
		// after the SSH peer has stopped accepting output.
		io.Copy(channel, output)
		io.Copy(io.Discard, output)
		output.Close()
		close(outputDone)
	}()
	process, err := startConsoleShell(console, job)
	if err != nil {
		go windows.ClosePseudoConsole(console)
		return 1, fmt.Errorf("启动 PowerShell: %w", err)
	}
	defer windows.CloseHandle(process.Process)
	go func() {
		io.Copy(input, channel)
		input.Close()
	}()
	exited := make(chan error, 1)
	go func() {
		_, waitErr := windows.WaitForSingleObject(process.Process, windows.INFINITE)
		exited <- waitErr
	}()

	var sessionErr error
	processExited := false
	waiting := true
	for waiting {
		select {
		case sessionErr = <-exited:
			processExited = true
			waiting = false
		case <-done:
			sessionErr = errors.New("终端连接已关闭")
			waiting = false
		case next, ok := <-resizes:
			if !ok {
				resizes = nil
				continue
			}
			if err := windows.ResizePseudoConsole(console, consoleCoord(next)); err != nil {
				sessionErr = err
				waiting = false
			}
		}
	}
	// The process handle remains open until its wait completes. This also
	// closes descendants that still hold the pseudoconsole open.
	windows.TerminateJobObject(job, 1)
	if !processExited {
		<-exited
	}
	var code uint32
	codeErr := windows.GetExitCodeProcess(process.Process, &code)
	go windows.ClosePseudoConsole(console)
	select {
	case <-outputDone:
	case <-done:
	case <-time.After(3 * time.Second):
		// A peer that stops reading must not keep the host session open.
	}
	if sessionErr != nil {
		return 1, sessionErr
	}
	return code, codeErr
}
