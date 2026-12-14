package main

import (
	"errors"
	"fmt"
	"runtime"
	"slices"
	"strings"
	"time"
	"unicode/utf16"
	"unsafe"

	"golang.org/x/sys/windows"
)

const unicodeTextFormat = 13 // CF_UNICODETEXT: movable memory containing NUL-terminated UTF-16.

var (
	clipboardUser32        = windows.NewLazySystemDLL("user32.dll")
	clipboardKernel        = windows.NewLazySystemDLL("kernel32.dll")
	openClipboard          = clipboardUser32.NewProc("OpenClipboard")
	closeClipboard         = clipboardUser32.NewProc("CloseClipboard")
	emptyClipboard         = clipboardUser32.NewProc("EmptyClipboard")
	getClipboardData       = clipboardUser32.NewProc("GetClipboardData")
	setClipboardData       = clipboardUser32.NewProc("SetClipboardData")
	formatAvailable        = clipboardUser32.NewProc("IsClipboardFormatAvailable")
	createClipboardWindow  = clipboardUser32.NewProc("CreateWindowExW")
	destroyClipboardWindow = clipboardUser32.NewProc("DestroyWindow")
	clipboardAlloc         = clipboardKernel.NewProc("GlobalAlloc")
	clipboardFree          = clipboardKernel.NewProc("GlobalFree")
	clipboardLock          = clipboardKernel.NewProc("GlobalLock")
	clipboardUnlock        = clipboardKernel.NewProc("GlobalUnlock")
	clipboardSize          = clipboardKernel.NewProc("GlobalSize")
	copyClipboardMemory    = clipboardKernel.NewProc("RtlMoveMemory")
)

func acquireClipboard(owner uintptr) error {
	var last error
	for n := 0; n < 8; n++ {
		if ok, _, err := openClipboard.Call(owner); ok != 0 {
			return nil
		} else {
			last = err
		}
		if n < 7 {
			time.Sleep(15 * time.Millisecond)
		}
	}
	return fmt.Errorf("无法打开本机剪贴板：%w", last)
}

func readClipboardText() (string, bool, error) {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	if err := acquireClipboard(0); err != nil {
		return "", false, err
	}
	defer closeClipboard.Call()
	if ok, _, _ := formatAvailable.Call(unicodeTextFormat); ok == 0 {
		return "", false, nil
	}
	memory, _, err := getClipboardData.Call(unicodeTextFormat)
	if memory == 0 {
		return "", false, err
	}
	return clipboardMemoryText(memory)
}

func clipboardMemoryText(memory uintptr) (string, bool, error) {
	size, _, _ := clipboardSize.Call(memory)
	// A MiB of LF characters expands to four MiB of CRLF UTF-16. GlobalSize
	// can also include allocator padding beyond the terminating NUL.
	if size < 2 || size > 4*maxClipboardBytes+64 {
		return "", false, nil
	}
	source, _, err := clipboardLock.Call(memory)
	if source == 0 {
		return "", false, err
	}
	units := make([]uint16, size/2)
	copyClipboardMemory.Call(uintptr(unsafe.Pointer(&units[0])), source, uintptr(2*len(units)))
	clipboardUnlock.Call(memory)
	end := slices.Index(units, uint16(0))
	if end < 0 {
		return "", false, nil
	}
	text := strings.ReplaceAll(string(utf16.Decode(units[:end])), "\r\n", "\n")
	if !validClipboardText(text) {
		return "", false, nil
	}
	return text, true, nil
}

func allocateClipboardText(text string) (uintptr, error) {
	text = strings.ReplaceAll(text, "\r\n", "\n")
	if !validClipboardText(text) {
		return 0, errors.New("剪贴板文字格式或长度无效")
	}
	units, err := windows.UTF16FromString(strings.ReplaceAll(text, "\n", "\r\n"))
	if err != nil {
		return 0, err
	}
	size := uintptr(2 * len(units))
	memory, _, err := clipboardAlloc.Call(2, size) // GMEM_MOVEABLE
	if memory == 0 {
		return 0, err
	}
	dst, _, err := clipboardLock.Call(memory)
	if dst == 0 {
		clipboardFree.Call(memory)
		return 0, err
	}
	copyClipboardMemory.Call(dst, uintptr(unsafe.Pointer(&units[0])), size)
	clipboardUnlock.Call(memory)
	return memory, nil
}

func writeClipboardText(text string) error {
	memory, err := allocateClipboardText(text)
	if err != nil {
		return err
	}
	defer func() {
		if memory != 0 {
			clipboardFree.Call(memory)
		}
	}()
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	// GUI launchers can redirect all handles and use CREATE_NO_WINDOW.
	// A real local owner is necessary: EmptyClipboard after OpenClipboard(NULL)
	// would leave the clipboard owner NULL and make SetClipboardData fail.
	className, _ := windows.UTF16PtrFromString("STATIC")
	const messageOnlyParent = ^uintptr(2) // HWND_MESSAGE (-3)
	owner, _, err := createClipboardWindow.Call(0, uintptr(unsafe.Pointer(className)), 0, 0,
		0, 0, 0, 0, messageOnlyParent, 0, 0, 0)
	if owner == 0 {
		return err
	}
	defer destroyClipboardWindow.Call(owner)
	if err := acquireClipboard(owner); err != nil {
		return err
	}
	defer closeClipboard.Call()
	if ok, _, err := emptyClipboard.Call(); ok == 0 {
		return err
	}
	if ok, _, err := setClipboardData.Call(unicodeTextFormat, memory); ok == 0 {
		return err
	}
	memory = 0 // System ownership transfers only after SetClipboardData succeeds.
	return nil
}
