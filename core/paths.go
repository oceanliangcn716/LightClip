package main

import (
	"strings"

	"golang.org/x/text/unicode/norm"
)

func pathKey(path string) string {
	return strings.ToLower(norm.NFC.String(path))
}
