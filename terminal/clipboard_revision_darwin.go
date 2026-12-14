package main

import (
	"bufio"
	"context"
	"strconv"
	"time"
)

// Query AppKit on demand through one child for the life of the approved
// session. A request after a remote write observes the current changeCount,
// rather than a potentially stale value cached by an asynchronous poller.
const queryPasteboardRevision = `function run() {
    ObjC.import('AppKit');
    var input = $.NSFileHandle.fileHandleWithStandardInput;
    var output = $.NSFileHandle.fileHandleWithStandardOutput;
    while (input.readDataOfLength(1).length > 0) {
        var n = $.NSPasteboard.generalPasteboard.changeCount;
        var line = $(String(n) + '\n').dataUsingEncoding($.NSUTF8StringEncoding);
        output.writeData(line);
    }
}`

func openClipboardRevision(ctx context.Context) (func() (uint64, bool), func()) {
	child, cancel := context.WithCancel(ctx)
	cmd := macPasteboardCommand(child, "/usr/bin/osascript", "-l", "JavaScript", "-e", queryPasteboardRevision)
	input, err := cmd.StdinPipe()
	if err != nil {
		cancel()
		return nil, func() {}
	}
	output, err := cmd.StdoutPipe()
	if err != nil {
		input.Close()
		cancel()
		return nil, func() {}
	}
	if err := cmd.Start(); err != nil {
		input.Close()
		output.Close()
		cancel()
		return nil, func() {}
	}
	replies := make(chan uint64, 1)
	done := make(chan struct{})
	go func() {
		scan := bufio.NewScanner(output)
		for scan.Scan() {
			n, err := strconv.ParseUint(scan.Text(), 10, 64)
			if err != nil {
				break
			}
			select {
			case replies <- n:
			case <-child.Done():
			}
		}
		close(replies)
		cancel()
		input.Close()
		cmd.Wait()
		close(done)
	}()

	read := func() (uint64, bool) {
		if child.Err() != nil {
			return 0, false
		}
		if _, err := input.Write([]byte{'?'}); err != nil {
			cancel()
			return 0, false
		}
		select {
		case n, ok := <-replies:
			return n, ok
		case <-child.Done():
		case <-time.After(2 * time.Second):
			cancel()
		}
		// Explicit transfer and ordinary content-change polling still work
		// if AppKit observation is unavailable on this Mac.
		return 0, false
	}
	return read, func() { cancel(); <-done }
}
