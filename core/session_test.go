package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"slices"
	"strings"
	"sync"
	"testing"
	"time"
)

type testNode struct {
	*session
	events chan event
}

func fixture(t *testing.T, password string) *testNode {
	t.Helper()
	events := make(chan event, 200)
	s, err := newSession(password, t.TempDir(), func(e event) { events <- e })
	if err != nil {
		t.Fatal(err)
	}
	node := &testNode{session: s, events: events}
	t.Cleanup(s.close)
	go func() {
		for {
			raw, err := s.tcp.AcceptTCP()
			if err != nil {
				return
			}
			// Route fixture traffic over loopback but use the production TLS,
			// PAKE, upload, download, control, and clipboard event paths.
			s.tasks <- struct{}{}
			go s.accept(raw, net.IPv4(127, 0, 0, 1))
		}
	}()
	return node
}

func link(a, b *testNode) {
	if a.id > b.id {
		a, b = b, a
	}
	address := (&net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: b.port}).String()
	go a.connect(b.id, address)
}

func expect(t *testing.T, node *testNode, match func(event) bool) event {
	t.Helper()
	timeout := time.NewTimer(12 * time.Second)
	defer timeout.Stop()
	for {
		select {
		case e := <-node.events:
			if match(e) {
				return e
			}
		case <-timeout.C:
			t.Fatal("timed out waiting for a clipboard event")
		}
	}
}

func expectPeers(t *testing.T, n *testNode, count int) {
	t.Helper()
	expect(t, n, func(e event) bool { return e.Event == "status" && e.Peers == count })
}

func publishText(t *testing.T, node *testNode, generation int, text string) {
	t.Helper()
	file := filepath.Join(t.TempDir(), "source.txt")
	if err := os.WriteFile(file, []byte(text), 0600); err != nil {
		t.Fatal(err)
	}
	node.invalidate(generation)
	node.publish(generation, "text", []string{file})
}

func applied(e event) bool { return e.Event == "apply" }

func fileContents(t *testing.T, e event) string {
	t.Helper()
	if len(e.Paths) != 1 {
		t.Fatalf("expected a single root, got %d", len(e.Paths))
	}
	data, err := os.ReadFile(e.Paths[0])
	if err != nil {
		t.Fatal(err)
	}
	return string(data)
}

func TestThreePeersAndNewJoin(t *testing.T) {
	nodes := []*testNode{fixture(t, "synthetic-group"), fixture(t, "synthetic-group"), fixture(t, "synthetic-group")}
	outsider := fixture(t, "another-group")
	for i, a := range nodes {
		link(a, outsider)
		for _, b := range nodes[i+1:] {
			link(a, b)
		}
	}
	for _, node := range nodes {
		expectPeers(t, node, 2)
	}
	const first = "第一份 👋\n另起一行"
	publishText(t, nodes[0], 1, first)
	for _, node := range nodes[1:] {
		received := expect(t, node, applied)
		if got := fileContents(t, received); got != first {
			t.Fatalf("Unicode text differed: %q", got)
		}
	}
	files := make([]string, len(nodes))
	for i := range nodes {
		files[i] = filepath.Join(t.TempDir(), "source.txt")
		if err := os.WriteFile(files[i], []byte{byte('0' + i)}, 0600); err != nil {
			t.Fatal(err)
		}
	}
	var start sync.WaitGroup
	start.Add(1)
	for i, node := range nodes {
		go func() {
			start.Wait()
			node.invalidate(2)
			node.publish(2, "text", []string{files[i]})
		}()
	}
	start.Done()
	timeout := time.Now().Add(12 * time.Second)
	var winner stamp
	for time.Now().Before(timeout) {
		var stamps []stamp
		for _, node := range nodes {
			node.mu.Lock()
			st := stamp{}
			if node.current != nil {
				st = node.current.stamp
			}
			stamps = append(stamps, st)
			node.mu.Unlock()
		}
		if stamps[0] == stamps[1] && stamps[1] == stamps[2] && stamps[0].Time > 0 {
			// The first item also converged, so check the new generation was
			// staged and the last concurrent item reached every member.
			complete := true
			for _, node := range nodes {
				node.mu.Lock()
				complete = complete && node.generation == 2 && node.stopStage == nil &&
					!node.localOrder.newer(node.current.stamp)
				node.mu.Unlock()
			}
			if complete {
				winner = stamps[0]
				break
			}
		}
		time.Sleep(10 * time.Millisecond)
	}
	if winner.Time == 0 {
		t.Fatal("three concurrent producers did not converge")
	}
	var survivor *testNode
	for _, node := range nodes {
		if node.id == winner.From {
			node.close()
		} else {
			survivor = node
		}
	}
	newcomer := fixture(t, "synthetic-group")
	link(newcomer, survivor)
	received := expect(t, newcomer, applied)
	if !strings.HasPrefix(received.ID, winner.From+"-") || received.Generation != 0 {
		t.Fatal("new peer did not receive the current snapshot after the source left")
	}
	if text := fileContents(t, received); !slices.Contains([]string{"0", "1", "2"}, text) {
		t.Fatalf("unexpected winner %q", text)
	}
	for _, node := range append(nodes, outsider) {
		for len(node.events) > 0 {
			<-node.events
		}
	}
	timer := time.NewTimer(500 * time.Millisecond)
	defer timer.Stop()
steady:
	for {
		select {
		case e := <-survivor.events:
			if applied(e) {
				t.Fatal("steady group repeated a clipboard application")
			}
		case e := <-outsider.events:
			if applied(e) || e.Peers > 0 {
				t.Fatal("wrong-password node entered the group")
			}
		case <-timer.C:
			break steady
		}
	}
	outsider.mu.Lock()
	defer outsider.mu.Unlock()
	if len(outsider.peers) != 0 || outsider.current != nil {
		t.Fatal("wrong-password peer was authenticated")
	}
}

func TestFolderImagesAndLimits(t *testing.T) {
	a, b := fixture(t, "folder-fixture"), fixture(t, "folder-fixture")
	link(a, b)
	expectPeers(t, a, 1)
	expectPeers(t, b, 1)
	source := t.TempDir()
	folder := filepath.Join(source, "照片")
	if err := os.MkdirAll(filepath.Join(folder, "空目录"), 0700); err != nil {
		t.Fatal(err)
	}
	payload := make([]byte, 2<<20)
	rand.Read(payload)
	if err := os.WriteFile(filepath.Join(folder, "雪.dat"), payload, 0600); err != nil {
		t.Fatal(err)
	}
	empty := filepath.Join(source, "空文件")
	if err := os.WriteFile(empty, nil, 0600); err != nil {
		t.Fatal(err)
	}
	a.invalidate(1)
	a.publish(1, "files", []string{folder, empty})
	copied := expect(t, b, applied)
	if len(copied.Paths) != 2 {
		t.Fatalf("expected 2 roots, got %d", len(copied.Paths))
	}
	data, err := os.ReadFile(filepath.Join(copied.Paths[0], "雪.dat"))
	if err != nil || !bytes.Equal(data, payload) {
		t.Fatal("nested file differed")
	}
	for _, file := range []string{filepath.Join(copied.Paths[0], "空目录"), copied.Paths[1]} {
		if _, err := os.Stat(file); err != nil {
			t.Fatal(err)
		}
	}
	var images []string
	for _, filename := range []string{"A.png", "B.png", "C.png"} {
		file := filepath.Join(source, filename)
		if err := os.WriteFile(file, []byte(filename), 0600); err != nil {
			t.Fatal(err)
		}
		images = append(images, file)
	}
	b.invalidate(1)
	b.publish(1, "images", images)
	pictures := expect(t, a, applied)
	if len(pictures.Paths) != 3 || pictures.Kind != "images" {
		t.Fatal("multi-image transport failed")
	}
	for i, file := range pictures.Paths {
		data, err := os.ReadFile(file)
		if err != nil || string(data) != filepath.Base(images[i]) {
			t.Fatal("image transport changed the bytes")
		}
	}
	for _, bad := range []string{"../x", "d/../x", "a\\b", "C:bad", "COM1.txt", "aux ", "a."} {
		if _, err := validateManifest(manifest{"files", []member{{Name: bad}}}); err == nil {
			t.Fatalf("accepted unsafe path %q", bad)
		}
	}
	if _, err := validateManifest(manifest{"files", []member{{Name: "x", Size: maxFiles}}}); err != nil {
		t.Fatal("128 GiB file limit not accepted")
	}
	if _, err := validateManifest(manifest{"files", []member{{Name: "x", Size: maxFiles + 1}}}); err == nil {
		t.Fatal("128 GiB + 1 accepted")
	}
	if _, err := validateManifest(manifest{"text", []member{{Name: "text.txt", Size: maxText}}}); err != nil {
		t.Fatal("64 MiB text limit not accepted")
	}
	if _, err := validateManifest(manifest{"text", []member{{Name: "text.txt", Size: maxText + 1}}}); err == nil {
		t.Fatal("64 MiB + 1 accepted")
	}
	if runtime.GOOS != "windows" {
		symlink := filepath.Join(source, "link")
		if err := os.Symlink(folder, symlink); err != nil {
			t.Fatal(err)
		}
		if _, err := capture(context.Background(), t.TempDir(), "files", []string{symlink}); err == nil {
			t.Fatal("accepted a selected symlink")
		}
	}
}

func TestDiscoveryFromLANAddress(t *testing.T) {
	var address net.IP
	for _, adapter := range localInterfaces() {
		if !adapter.IP.IsLoopback() && adapter.IP.IsGlobalUnicast() {
			address = adapter.IP
			break
		}
	}
	if address == nil {
		t.Skip("no active non-loopback IPv4 interface")
	}
	left := fixture(t, "lan-discovery-fixture")
	right := fixture(t, "lan-discovery-fixture")
	if left.id > right.id {
		left, right = right, left
	}
	watcher, err := broadcastSocket(0)
	if err != nil {
		t.Fatal(err)
	}
	defer watcher.Close()
	sender, err := net.ListenUDP("udp4", &net.UDPAddr{IP: address, Port: lanPort})
	if err != nil {
		t.Skip("the discovery port is already in use on the LAN interface")
	}
	defer sender.Close()
	beacon, err := json.Marshal(header{Op: protocol, ID: right.id, Port: right.port})
	if err != nil {
		t.Fatal(err)
	}
	localBeacon, err := json.Marshal(header{Op: protocol, ID: left.id, Port: left.port})
	if err != nil {
		t.Fatal(err)
	}
	go left.readDiscovery(watcher, localBeacon)
	destination := &net.UDPAddr{IP: address, Port: watcher.LocalAddr().(*net.UDPAddr).Port}
	if _, err := sender.WriteToUDP(beacon, destination); err != nil {
		t.Fatal(err)
	}
	expectPeers(t, left, 1)
	expectPeers(t, right, 1)
	publishText(t, right, 1, "LAN test")
	if got := fileContents(t, expect(t, left, applied)); got != "LAN test" {
		t.Fatal("LAN copy differed")
	}
}

func TestNewLocalCopyCancelsIncompleteRemote(t *testing.T) {
	a, b := fixture(t, "cancel-fixture"), fixture(t, "cancel-fixture")
	link(a, b)
	expectPeers(t, a, 1)
	expectPeers(t, b, 1)
	file := filepath.Join(t.TempDir(), "large.txt")
	object, err := os.Create(file)
	if err != nil {
		t.Fatal(err)
	}
	if err := object.Truncate(512 << 20); err != nil {
		t.Fatal(err)
	}
	object.Close()
	a.invalidate(1)
	a.publish(1, "files", []string{file})
	until := time.Now().Add(8 * time.Second)
	for {
		b.mu.Lock()
		downloading := b.fetch != nil
		b.mu.Unlock()
		if downloading {
			break
		}
		if time.Now().After(until) {
			t.Fatal("the large download never started")
		}
		time.Sleep(time.Millisecond)
	}
	publishText(t, b, 1, "new local copy")
	if got := fileContents(t, expect(t, a, applied)); got != "new local copy" {
		t.Fatal("new local copy did not win")
	}
	for len(b.events) > 0 {
		if applied(<-b.events) {
			t.Fatal("superseded remote transfer wrote the clipboard")
		}
	}
}

func TestLargeTransfer(t *testing.T) {
	if os.Getenv("LIGHTCLIP_BIG_TEST") == "" {
		t.Skip("set LIGHTCLIP_BIG_TEST=1 for a 6 GiB encrypted transport test")
	}
	a, b := fixture(t, "large-fixture"), fixture(t, "large-fixture")
	link(a, b)
	expectPeers(t, a, 1)
	expectPeers(t, b, 1)
	file := filepath.Join(t.TempDir(), "large.bin")
	source, err := os.Create(file)
	if err != nil {
		t.Fatal(err)
	}
	const size = 6 << 30
	if err := source.Truncate(size); err != nil {
		t.Fatal(err)
	}
	sample := []byte("LC-6G")
	for _, offset := range []int64{0, size / 2, size - int64(len(sample))} {
		if _, err := source.WriteAt(sample, offset); err != nil {
			t.Fatal(err)
		}
	}
	source.Close()
	start := time.Now()
	a.invalidate(1)
	a.publish(1, "files", []string{file})
	deadline := time.After(3 * time.Minute)
	for {
		select {
		case e := <-b.events:
			if !applied(e) {
				continue
			}
			received, err := os.Open(e.Paths[0])
			if err != nil {
				t.Fatal(err)
			}
			defer received.Close()
			info, err := received.Stat()
			if err != nil || info.Size() != size {
				t.Fatal("received wrong file length")
			}
			data := make([]byte, len(sample))
			for _, offset := range []int64{0, size / 2, size - int64(len(sample))} {
				if _, err := received.ReadAt(data, offset); err != nil || !bytes.Equal(data, sample) {
					t.Fatal("incorrect content at large offset")
				}
			}
			t.Logf("6 GiB encrypted loopback streamed in %s", time.Since(start).Round(time.Millisecond))
			return
		case <-deadline:
			t.Fatal("large transfer timed out")
		}
	}
}
