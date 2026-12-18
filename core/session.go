package main

import (
	"context"
	"crypto/rand"
	"crypto/tls"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"sync"
	"time"
)

const maxPeers = 128
const maxTransfers = 8

type peer struct {
	notify chan struct{}
	wire   wire
}

type take struct {
	header
	sources []downloadSource
	epoch   int
}

type downloadSource struct {
	id      string
	address string
}

type sharedContent struct {
	*content
	ctx    context.Context
	cancel context.CancelFunc
	users  int
}

type session struct {
	ctx         context.Context
	cancel      context.CancelFunc
	mu          sync.Mutex
	password    []byte
	dir         string
	id          string
	tcp         *net.TCPListener
	udp         *net.UDPConn
	port        int
	cfg         *tls.Config
	write       func(event)
	peers       map[string]*peer
	tasks       chan struct{}
	uploads     chan struct{}
	blocked     map[string]time.Time
	lastSeen    map[string]sighting
	interfaceIP []net.IPNet
	generation  int
	localOrder  stamp
	clock       int64
	current     *sharedContent
	fetch       *take
	stopFetch   context.CancelFunc
	stopStage   context.CancelFunc
	stageID     uint64
}

func newSession(password string, dir string, emit func(event)) (*session, error) {
	if err := os.MkdirAll(dir, 0700); err != nil {
		return nil, errCache
	}
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4zero})
	if err != nil {
		return nil, err
	}
	cfg, err := newTLS()
	if err != nil {
		_ = listener.Close()
		return nil, err
	}
	var identifier [16]byte
	rand.Read(identifier[:])
	ctx, cancel := context.WithCancel(context.Background())
	s := &session{
		ctx: ctx, cancel: cancel, tcp: listener, port: listener.Addr().(*net.TCPAddr).Port,
		id: hex.EncodeToString(identifier[:]), cfg: cfg, password: []byte(password), dir: dir, write: emit,
		peers: make(map[string]*peer), blocked: make(map[string]time.Time), lastSeen: make(map[string]sighting),
		tasks: make(chan struct{}, maxPeers+maxTransfers+16), uploads: make(chan struct{}, maxTransfers),
	}
	s.interfaceIP = localInterfaces()
	return s, nil
}

func (s *session) close() {
	s.cancel()
	_ = s.tcp.Close()
	if s.udp != nil {
		_ = s.udp.Close()
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.replace(nil)
	s.fetch = nil
	for _, p := range s.peers {
		_ = p.wire.Close()
	}
}

func (s *session) emit(e event) {
	if s.ctx.Err() == nil {
		s.write(e)
	}
}

func (s *session) status(message string) {
	s.emit(event{Event: "status", Peers: len(s.peers), Message: message})
}

func (s *session) peerStatus() {
	if len(s.peers) == 0 {
		s.status("正在寻找同密码设备")
	} else {
		s.status(fmt.Sprintf("已连接 %d 台设备", len(s.peers)))
	}
}

func (s *session) nextStamp() stamp {
	s.clock = max(s.clock+1, time.Now().UnixMicro())
	return stamp{Time: s.clock, From: s.id}
}

func (s *session) invalidate(generation int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if generation < s.generation {
		return
	}
	s.generation = generation
	s.localOrder = s.nextStamp()
	s.stageID++
	if s.stopFetch != nil {
		s.stopFetch()
		s.stopFetch = nil
		s.fetch = nil
	}
	if s.stopStage != nil {
		s.stopStage()
		s.stopStage = nil
	}
}

func (s *session) publish(generation int, kind string, paths []string) {
	s.mu.Lock()
	if s.ctx.Err() != nil || generation != s.generation {
		s.mu.Unlock()
		s.emit(event{Event: "captured", Generation: generation})
		return
	}
	if s.localOrder == (stamp{}) {
		s.localOrder = s.nextStamp()
	}
	order := s.localOrder
	if s.stopStage != nil {
		s.stopStage()
	}
	if s.stopFetch != nil && order.newer(s.fetch.Stamp) {
		s.stopFetch()
		s.stopFetch = nil
		s.fetch = nil
	}
	ctx, cancel := context.WithCancel(s.ctx)
	s.stopStage = cancel
	s.stageID++
	stageID := s.stageID
	s.mu.Unlock()
	go func() {
		defer cancel()
		c, err := capture(ctx, s.dir, kind, paths)
		s.mu.Lock()
		defer s.mu.Unlock()
		s.emit(event{Event: "captured", Generation: generation})
		if s.stageID != stageID || ctx.Err() != nil {
			if c != nil {
				c.close()
				if c.folder != "" {
					_ = os.RemoveAll(c.folder)
				}
			}
			return
		}
		s.stopStage = nil
		if err != nil {
			s.status(err.Error())
			return
		}
		if s.current != nil && !order.newer(s.current.stamp) {
			c.close()
			if c.folder != "" {
				_ = os.RemoveAll(c.folder)
			}
			return
		}
		c.stamp = order
		s.replace(c)
		s.status("已更新群组剪贴板")
	}()
}

func (s *session) replace(c *content) {
	if old := s.current; old != nil {
		old.cancel()
		if old.users == 0 {
			old.close()
		}
	}
	s.current = nil
	if c == nil {
		return
	}
	ctx, cancel := context.WithCancel(s.ctx)
	s.current = &sharedContent{content: c, ctx: ctx, cancel: cancel}
	// Only the latest immutable stamp matters. A full notification channel already
	// promises a snapshot, and incoming copies never acquire a new stamp.
	for _, p := range s.peers {
		select {
		case p.notify <- struct{}{}:
		default:
		}
	}
}

func (s *session) want(peerID, addr string, h header) {
	if h.Op != "offer" || !h.Stamp.valid() || h.Stamp.From == s.id ||
		h.Kind != "text" && h.Kind != "images" && h.Kind != "files" {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if !h.Stamp.newer(s.localOrder) || s.current != nil && !h.Stamp.newer(s.current.stamp) {
		return
	}
	s.clock = max(s.clock, h.Stamp.Time)
	source := downloadSource{id: peerID, address: addr}
	if current := s.fetch; current != nil && !h.Stamp.newer(current.Stamp) {
		if h.Stamp == current.Stamp && h.Kind == current.Kind && len(current.sources) < maxPeers {
			for _, existing := range current.sources {
				if existing == source {
					return
				}
			}
			current.sources = append(current.sources, source)
		}
		return
	}
	if s.stopFetch != nil {
		s.stopFetch()
	}
	ctx, cancel := context.WithCancel(s.ctx)
	s.stopFetch = cancel
	pull := &take{header: h, sources: []downloadSource{source}, epoch: s.generation}
	s.fetch = pull
	go s.download(ctx, pull, cancel)
}

func (s *session) download(ctx context.Context, pull *take, cancel context.CancelFunc) {
	defer cancel()
	var c *content
	var err error
	for attempt := 0; attempt < 3; attempt++ {
		s.mu.Lock()
		source := pull.sources[attempt%len(pull.sources)]
		s.mu.Unlock()
		c, err = s.get(ctx, pull.header, source)
		if err == nil || ctx.Err() != nil {
			break
		}
		timer := time.NewTimer(time.Duration(attempt+1) * 250 * time.Millisecond)
		select {
		case <-timer.C:
		case <-ctx.Done():
			timer.Stop()
		}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.fetch != pull || ctx.Err() != nil || s.generation != pull.epoch {
		if c != nil {
			c.close()
			_ = os.RemoveAll(c.folder)
		}
		return
	}
	s.fetch, s.stopFetch = nil, nil
	if err != nil {
		s.status("未能收完这次剪贴板内容")
		return
	}
	s.replace(c)
	s.emit(event{Event: "apply", ID: fmt.Sprintf("%s-%d", c.stamp.From, c.stamp.Time),
		Generation: s.generation, Kind: c.Kind, Paths: c.paths})
	s.status("已收到群组剪贴板")
}

func (s *session) get(ctx context.Context, offer header, source downloadSource) (*content, error) {
	raw, err := (&net.Dialer{Timeout: 3 * time.Second}).DialContext(ctx, "tcp4", source.address)
	if err != nil {
		return nil, err
	}
	defer raw.Close()
	stop := context.AfterFunc(ctx, func() { _ = raw.Close() })
	defer stop()
	_ = raw.SetDeadline(time.Now().Add(5 * time.Second))
	w, _, err := authenticated(tls.Client(raw, clientTLS), s.password, s.id, source.id, s.port, true)
	if err != nil {
		return nil, err
	}
	if err := w.send(header{Op: "fetch", Stamp: offer.Stamp}); err != nil {
		return nil, err
	}
	_ = raw.SetDeadline(time.Now().Add(18 * time.Second))
	return receiveContent(ctx, w, s.dir, offer)
}

func (s *session) upload(w wire, requested stamp) {
	select {
	case s.uploads <- struct{}{}:
		defer func() { <-s.uploads }()
	default:
		return
	}
	s.mu.Lock()
	c := s.current
	if c == nil || c.stamp != requested {
		s.mu.Unlock()
		return
	}
	c.users++
	s.mu.Unlock()
	defer func() {
		s.mu.Lock()
		defer s.mu.Unlock()
		c.users--
		if c.users == 0 && c.ctx.Err() != nil {
			c.close()
		}
	}()
	stop := context.AfterFunc(c.ctx, func() { _ = w.Conn.Close() })
	defer stop()
	_ = w.SetWriteDeadline(time.Now().Add(15 * time.Second))
	if err := sendContent(c.ctx, w, c.content); errors.Is(err, errSource) || errors.Is(err, io.ErrUnexpectedEOF) {
		s.mu.Lock()
		s.status(errSource.Error())
		s.mu.Unlock()
	}
}

func (s *session) signals(id, address string, w wire) {
	p := &peer{wire: w, notify: make(chan struct{}, 1)}
	s.mu.Lock()
	if s.ctx.Err() != nil || len(s.peers) >= maxPeers || s.peers[id] != nil {
		s.mu.Unlock()
		return
	}
	s.peers[id] = p
	p.notify <- struct{}{}
	s.peerStatus()
	s.mu.Unlock()
	defer func() {
		_ = w.Conn.Close()
		s.mu.Lock()
		delete(s.peers, id)
		s.peerStatus()
		s.mu.Unlock()
	}()

	_ = w.SetDeadline(time.Time{})
	done := make(chan struct{})
	defer close(done)
	go s.sendSignals(p, done)
	for {
		_ = w.SetReadDeadline(time.Now().Add(35 * time.Second))
		var h header
		if err := w.receive(&h, controlLimit); err != nil {
			return
		}
		switch h.Op {
		case "offer":
			s.want(id, address, h)
		case "ping":
		default:
			return
		}
	}
}

func (s *session) sendSignals(p *peer, done <-chan struct{}) {
	timer := time.NewTicker(12 * time.Second)
	defer timer.Stop()
	last := stamp{}
	for {
		var h header
		select {
		case <-done:
			return
		case <-s.ctx.Done():
			return
		case <-timer.C:
			h.Op = "ping"
		case <-p.notify:
			s.mu.Lock()
			if c := s.current; c != nil && c.stamp.newer(last) {
				last = c.stamp
				h = header{Op: "offer", Stamp: c.stamp, Kind: c.Kind}
			}
			s.mu.Unlock()
			if h.Op == "" {
				continue
			}
		}
		_ = p.wire.SetWriteDeadline(time.Now().Add(5 * time.Second))
		if err := p.wire.send(h); err != nil {
			_ = p.wire.Conn.Close()
			return
		}
	}
}

func (s *session) serve() {
	for {
		raw, err := s.tcp.AcceptTCP()
		if err != nil {
			return
		}
		address := raw.RemoteAddr().(*net.TCPAddr).IP
		if !s.allowed(address) {
			_ = raw.Close()
			continue
		}
		s.mu.Lock()
		blocked := time.Now().Before(s.blocked[address.String()])
		s.mu.Unlock()
		if blocked {
			_ = raw.Close()
			continue
		}
		select {
		case s.tasks <- struct{}{}:
			go s.accept(raw, address)
		default:
			_ = raw.Close()
		}
	}
}

func (s *session) accept(raw *net.TCPConn, address net.IP) {
	defer func() { <-s.tasks }()
	defer raw.Close()
	stop := context.AfterFunc(s.ctx, func() { _ = raw.Close() })
	defer stop()
	_ = raw.SetDeadline(time.Now().Add(5 * time.Second))
	w, remote, err := authenticated(tls.Server(raw, s.cfg), s.password, s.id, "", s.port, false)
	if err != nil {
		if err == errAuth {
			s.mu.Lock()
			if len(s.blocked) < maxPeers {
				s.blocked[address.String()] = time.Now().Add(3 * time.Second)
			}
			s.mu.Unlock()
		}
		return
	}
	var h header
	if err := w.receive(&h, controlLimit); err != nil {
		return
	}
	switch h.Op {
	case "listen":
		if remote.ID < s.id {
			s.signals(remote.ID, net.JoinHostPort(address.String(), fmt.Sprint(remote.Port)), w)
		}
	case "fetch":
		s.upload(w, h.Stamp)
	}
}
