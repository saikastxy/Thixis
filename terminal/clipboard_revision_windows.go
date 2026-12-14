package main

import "context"

var clipboardSequenceNumber = clipboardUser32.NewProc("GetClipboardSequenceNumber")

func openClipboardRevision(ctx context.Context) (func() (uint64, bool), func()) {
	return func() (uint64, bool) {
		n, _, _ := clipboardSequenceNumber.Call()
		// The API returns zero if this process cannot query the window station.
		return uint64(uint32(n)), n != 0
	}, func() {}
}
