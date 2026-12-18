package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"net"
	"os"
	"path"
	"path/filepath"
	"slices"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"
)

const maxItems = 50000
const maxText = 64 << 20
const maxImage = 256 << 20
const maxImages = 32
const maxImageBatch = 512 << 20
const maxFiles = 128 << 30
const bufferSize = 256 << 10
const cacheTTL = 24 * time.Hour

var errLimit = errors.New("内容超过同步上限")
var errSource = errors.New("无法读取所选内容，或源文件在同步期间发生变化")
var errNames = errors.New("文件名冲突，或含 Windows 不支持的名称、链接或特殊文件")
var errCache = errors.New("无法写入同步缓存，请检查剩余空间和权限")

type member struct {
	Name string `json:"name"`
	Size int64  `json:"size"`
	Dir  bool   `json:"dir,omitempty"`
}

type manifest struct {
	Kind    string   `json:"kind"`
	Entries []member `json:"entries"`
}

type sourceFile struct {
	root *os.Root
	name string
	info fs.FileInfo
}

type content struct {
	stamp
	manifest
	files  []sourceFile
	paths  []string
	folder string
}

func (c *content) close() {
	seen := make(map[*os.Root]bool)
	for _, file := range c.files {
		if file.root != nil && !seen[file.root] {
			_ = file.root.Close()
			seen[file.root] = true
		}
	}
}

func validComponent(s string) bool {
	if s == "" || s == "." || s == ".." || len(s) > 255 || !utf8.ValidString(s) ||
		strings.ContainsAny(s, "\\\\/:*?\"<>|") || strings.TrimRight(s, " .") != s ||
		strings.IndexFunc(s, unicode.IsControl) >= 0 {
		return false
	}
	stem, _, _ := strings.Cut(s, ".")
	stem = strings.ToUpper(strings.TrimRight(stem, " "))
	if slices.Contains([]string{"CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"}, stem) {
		return false
	}
	for _, prefix := range []string{"COM", "LPT"} {
		if tail, ok := strings.CutPrefix(stem, prefix); ok && len([]rune(tail)) == 1 &&
			strings.Contains("123456789¹²³", tail) {
			return false
		}
	}
	return true
}

func validateManifest(m manifest) ([]string, error) {
	if len(m.Entries) == 0 || len(m.Entries) > maxItems {
		return nil, errLimit
	}
	var limit, perFile int64
	switch m.Kind {
	case "text":
		if len(m.Entries) != 1 || m.Entries[0].Name != "text.txt" {
			return nil, errProtocol
		}
		limit, perFile = maxText, maxText
	case "images":
		if len(m.Entries) > maxImages {
			return nil, errLimit
		}
		limit, perFile = maxImageBatch, maxImage
	case "files":
		limit, perFile = maxFiles, maxFiles
	default:
		return nil, errProtocol
	}
	type previous struct {
		actual string
		dir    bool
	}
	var roots []string
	var total int64
	seen := make(map[string]previous, len(m.Entries))
	for i, entry := range m.Entries {
		if entry.Size < 0 || entry.Size > perFile || entry.Size > limit-total {
			return nil, errLimit
		}
		total += entry.Size
		if entry.Dir && (entry.Size != 0 || m.Kind != "files") {
			return nil, errProtocol
		}
		if m.Kind == "images" && (entry.Name != fmt.Sprintf("图片-%02d.png", i+1) || entry.Size == 0) {
			return nil, errProtocol
		}
		pieces := strings.Split(entry.Name, "/")
		if len(entry.Name) > 4096 || len(pieces) > 128 {
			return nil, errNames
		}
		for _, part := range pieces {
			if !validComponent(part) {
				return nil, errNames
			}
		}
		folded := pathKey(entry.Name)
		if _, used := seen[folded]; used {
			return nil, errNames
		}
		if len(pieces) == 1 {
			roots = append(roots, entry.Name)
		} else {
			parent := path.Dir(entry.Name)
			if p, ok := seen[pathKey(parent)]; !ok || !p.dir || p.actual != parent {
				return nil, errNames
			}
		}
		seen[folded] = previous{entry.Name, entry.Dir}
	}
	return roots, nil
}

func capture(ctx context.Context, dir string, kind string, paths []string) (*content, error) {
	c := &content{manifest: manifest{Kind: kind}}
	done := false
	defer func() {
		if !done && c.folder != "" {
			_ = os.RemoveAll(c.folder)
		}
	}()
	if len(paths) == 0 || len(paths) > maxItems ||
		kind == "text" && len(paths) != 1 || kind == "images" && len(paths) > maxImages {
		return nil, errLimit
	}
	if kind != "files" && kind != "text" && kind != "images" {
		return nil, errProtocol
	}
	var total int64
	seen := make(map[string]bool)
	knownRoots := make(map[string]*os.Root)
	defer func() {
		// Source files keep their roots. Other roots belong only to this walk.
		if kind != "files" || !done {
			for _, root := range knownRoots {
				_ = root.Close()
			}
		}
	}()
	buffer := make([]byte, bufferSize)
	for i, raw := range paths {
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		if !filepath.IsAbs(raw) || !localPath(raw) {
			return nil, errSource
		}
		absolute := filepath.Clean(raw)
		if seen[absolute] {
			continue
		}
		seen[absolute] = true
		name := filepath.Base(absolute)
		if !validComponent(name) {
			return nil, errNames
		}
		dir := filepath.Dir(absolute)
		root := knownRoots[dir]
		var err error
		if root == nil {
			root, err = os.OpenRoot(dir)
			if err != nil {
				return nil, errSource
			}
			knownRoots[dir] = root
		}
		add := func(relative, display string, info fs.FileInfo) error {
			if err := ctx.Err(); err != nil {
				return err
			}
			if !info.IsDir() && !info.Mode().IsRegular() {
				return errNames
			}
			size := info.Size()
			if info.IsDir() {
				size = 0
			}
			limit, entryLimit := int64(maxFiles), int64(maxFiles)
			if kind == "text" {
				limit, entryLimit = maxText, maxText
			}
			if kind == "images" {
				limit, entryLimit = maxImageBatch, maxImage
			}
			if len(c.Entries) >= maxItems || size < 0 || size > entryLimit || size > limit-total {
				return errLimit
			}
			total += size
			c.Entries = append(c.Entries, member{Name: display, Size: size, Dir: info.IsDir()})
			c.files = append(c.files, sourceFile{root: root, name: relative, info: info})
			return nil
		}
		if kind == "files" {
			if info, err := root.Lstat(name); err != nil || !info.IsDir() && !info.Mode().IsRegular() {
				return nil, errNames
			}
			err = fs.WalkDir(root.FS(), name, func(relative string, entry fs.DirEntry, walkErr error) error {
				if walkErr != nil {
					return errSource
				}
				if len(relative) > 4096 || strings.Count(relative, "/") >= 128 {
					return errNames
				}
				info, statErr := entry.Info()
				if statErr != nil {
					return errSource
				}
				return add(filepath.FromSlash(relative), relative, info)
			})
		} else {
			info, statErr := root.Lstat(name)
			if statErr != nil || !info.Mode().IsRegular() {
				err = errSource
			} else if kind == "text" {
				err = add(name, "text.txt", info)
			} else {
				err = add(name, fmt.Sprintf("图片-%02d.png", i+1), info)
			}
		}
		if err != nil {
			return nil, err
		}
	}
	roots, err := validateManifest(c.manifest)
	if err != nil {
		return nil, err
	}
	if kind != "files" {
		c.folder, err = os.MkdirTemp(dir, "lcout-")
		if err != nil {
			return nil, errCache
		}
		for i, entry := range c.Entries {
			file, createErr := os.OpenFile(filepath.Join(c.folder, entry.Name), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
			if createErr != nil {
				return nil, errCache
			}
			copyErr := c.files[i].copy(ctx, file, buffer)
			closeErr := file.Close()
			if copyErr != nil {
				return nil, copyErr
			}
			if closeErr != nil {
				return nil, errCache
			}
		}
		c.files = nil
		if err := c.useCache(roots); err != nil {
			return nil, err
		}
	}
	done = true
	return c, nil
}

func (c *content) useCache(roots []string) error {
	root, err := os.OpenRoot(c.folder)
	if err != nil {
		return errCache
	}
	files := make([]sourceFile, 0, len(c.Entries))
	for _, entry := range c.Entries {
		name := filepath.FromSlash(entry.Name)
		info, err := root.Lstat(name)
		if err != nil {
			_ = root.Close()
			return errCache
		}
		files = append(files, sourceFile{root: root, name: name, info: info})
	}
	for _, name := range roots {
		c.paths = append(c.paths, filepath.Join(c.folder, name))
	}
	c.files = files
	return nil
}

func sameFile(expected, current fs.FileInfo) bool {
	return current.Mode().IsRegular() && os.SameFile(expected, current) &&
		current.Size() == expected.Size() && current.ModTime().Equal(expected.ModTime())
}

func (s sourceFile) copy(ctx context.Context, out io.Writer, buffer []byte) error {
	current, err := s.root.Lstat(s.name)
	if err != nil || !sameFile(s.info, current) {
		return errSource
	}
	file, err := s.root.Open(s.name)
	if err != nil {
		return errSource
	}
	defer file.Close()
	now, err := file.Stat()
	if err != nil || !sameFile(s.info, now) {
		return errSource
	}
	if err := copyBytes(ctx, out, file, s.info.Size(), buffer); err != nil {
		return err
	}
	end, err := file.Stat()
	if err != nil || !sameFile(s.info, end) {
		return errSource
	}
	return nil
}

func copyBytes(ctx context.Context, out io.Writer, in io.Reader, remaining int64, buffer []byte) error {
	for remaining > 0 {
		if err := ctx.Err(); err != nil {
			return err
		}
		if conn, ok := out.(net.Conn); ok {
			_ = conn.SetWriteDeadline(time.Now().Add(15 * time.Second))
		}
		count := min(remaining, int64(len(buffer)))
		if _, err := io.ReadFull(in, buffer[:count]); err != nil {
			return err
		}
		if n, err := out.Write(buffer[:count]); err != nil {
			return err
		} else if int64(n) != count {
			return io.ErrShortWrite
		}
		remaining -= count
	}
	return nil
}

type timedReader struct {
	wire
}

func (r timedReader) Read(b []byte) (int, error) {
	_ = r.SetReadDeadline(time.Now().Add(18 * time.Second))
	return r.in.Read(b)
}

func sendContent(ctx context.Context, w wire, c *content) error {
	if err := w.send(c.manifest); err != nil {
		return err
	}
	buffer := make([]byte, bufferSize)
	for i, entry := range c.Entries {
		if !entry.Dir {
			if err := c.files[i].copy(ctx, w, buffer); err != nil {
				return err
			}
		}
	}
	_ = w.SetWriteDeadline(time.Now().Add(5 * time.Second))
	return w.send(header{Op: "done", Stamp: c.stamp})
}

func receiveContent(ctx context.Context, w wire, dir string, offer header) (*content, error) {
	var m manifest
	if err := w.receive(&m, maxFrame); err != nil {
		return nil, err
	}
	if m.Kind != offer.Kind {
		return nil, errProtocol
	}
	roots, err := validateManifest(m)
	if err != nil {
		return nil, err
	}
	folder, err := os.MkdirTemp(dir, "lcdata-")
	if err != nil {
		return nil, errCache
	}
	c := &content{stamp: offer.Stamp, manifest: m, folder: folder}
	ok := false
	defer func() {
		if !ok {
			c.close()
			_ = os.RemoveAll(folder)
		}
	}()
	buffer := make([]byte, bufferSize)
	for _, entry := range m.Entries {
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		target := filepath.Join(folder, filepath.FromSlash(entry.Name))
		if entry.Dir {
			if err := os.Mkdir(target, 0700); err != nil {
				return nil, errCache
			}
			continue
		}
		file, err := os.OpenFile(target, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
		if err != nil {
			return nil, errCache
		}
		err = copyBytes(ctx, file, timedReader{w}, entry.Size, buffer)
		closeErr := file.Close()
		if err != nil {
			return nil, err
		}
		if closeErr != nil {
			return nil, errCache
		}
	}
	_ = w.SetReadDeadline(time.Now().Add(18 * time.Second))
	var end header
	if err := w.receive(&end, controlLimit); err != nil || end.Op != "done" || end.Stamp != offer.Stamp {
		return nil, errSource
	}
	if err := c.useCache(roots); err != nil {
		return nil, err
	}
	ok = true
	return c, nil
}

func pruneCache(folder, keep string) {
	entries, err := os.ReadDir(folder)
	if err != nil {
		return
	}
	cutoff := time.Now().Add(-cacheTTL)
	for _, entry := range entries {
		if !entry.IsDir() || !(strings.HasPrefix(entry.Name(), "lcdata-") || strings.HasPrefix(entry.Name(), "lcout-")) {
			continue
		}
		name := filepath.Join(folder, entry.Name())
		if info, err := entry.Info(); err == nil && name != keep && info.ModTime().Before(cutoff) {
			_ = os.RemoveAll(name)
		}
	}
}
