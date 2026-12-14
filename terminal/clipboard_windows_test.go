package main

import (
	"strings"
	"testing"
)

// Use real movable global memory without opening or changing the user's clipboard.
func TestClipboardGlobalMemoryRoundTrip(t *testing.T) {
	for _, input := range []string{"多语言 🔬\n第二行", "", "line\r\nend", strings.Repeat("\n", maxClipboardBytes)} {
		memory, err := allocateClipboardText(input)
		if err != nil {
			t.Fatal(err)
		}
		text, present, err := clipboardMemoryText(memory)
		clipboardFree.Call(memory)
		if err != nil || !present || text != strings.ReplaceAll(input, "\r\n", "\n") {
			t.Fatalf("failed to round-trip %d bytes, got %d bytes (present %v, error %v)", len(input), len(text), present, err)
		}
	}
	for _, invalid := range []string{strings.Repeat("a", maxClipboardBytes+1), "a\x00b", "\xff"} {
		if memory, err := allocateClipboardText(invalid); err == nil {
			clipboardFree.Call(memory)
			t.Fatalf("accepted invalid text of %d bytes", len(invalid))
		}
	}
}
