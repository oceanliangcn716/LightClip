package main

import (
	"context"
	"crypto/tls"
	"encoding/json"
	"net"
	"strconv"
	"time"
)

const lanPort = 49326

type sighting struct {
	at      time.Time
	retry   time.Time
	address string
}

func localInterfaces() []net.IPNet {
	adapters, err := net.Interfaces()
	if err != nil {
		return nil
	}
	var subnets []net.IPNet
	for _, iface := range adapters {
		if iface.Flags&net.FlagUp == 0 || iface.Flags&(net.FlagBroadcast|net.FlagLoopback) == 0 {
			continue
		}
		addrs, err := iface.Addrs()
		if err != nil {
			continue
		}
		for _, addr := range addrs {
			subnet, ok := addr.(*net.IPNet)
			if ok && subnet.IP.To4() != nil {
				subnets = append(subnets, *subnet)
			}
		}
	}
	return subnets
}

func (s *session) allowed(ip net.IP) bool {
	if ip.IsLoopback() || !ip.IsGlobalUnicast() && !ip.IsLinkLocalUnicast() {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, subnet := range s.interfaceIP {
		if subnet.Contains(ip) {
			return true
		}
	}
	return false
}

func broadcastSocket(port int) (*net.UDPConn, error) {
	udp, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4zero, Port: port})
	if err != nil {
		return nil, err
	}
	control, err := udp.SyscallConn()
	if err == nil {
		var sockErr error
		err = control.Control(func(fd uintptr) { sockErr = setBroadcast(fd) })
		if err == nil {
			err = sockErr
		}
	}
	if err != nil {
		_ = udp.Close()
		return nil, err
	}
	return udp, nil
}

func (s *session) discover(udp *net.UDPConn) {
	defer udp.Close()
	beacon, _ := json.Marshal(header{Op: protocol, ID: s.id, Port: s.port})
	go s.readDiscovery(udp, beacon)
	ticker := time.NewTicker(3 * time.Second)
	defer ticker.Stop()
	prune := time.NewTicker(time.Hour)
	defer prune.Stop()
	go pruneCache(s.dir, "")
	for {
		s.broadcast(udp, beacon)
		select {
		case <-s.ctx.Done():
			return
		case <-ticker.C:
		case <-prune.C:
			s.mu.Lock()
			keep := ""
			if c := s.current; c != nil {
				keep = c.folder
			}
			s.mu.Unlock()
			pruneCache(s.dir, keep)
		}
	}
}

func (s *session) broadcast(udp *net.UDPConn, beacon []byte) {
	addrs := localInterfaces()
	s.mu.Lock()
	s.interfaceIP = addrs
	now := time.Now()
	for key, last := range s.lastSeen {
		if now.Sub(last.at) > 45*time.Second {
			delete(s.lastSeen, key)
		}
	}
	for ip, deadline := range s.blocked {
		if now.After(deadline) {
			delete(s.blocked, ip)
		}
	}
	s.mu.Unlock()
	destinations := make(map[string]bool)
	for _, subnet := range addrs {
		ip := subnet.IP.To4()
		if ip.IsLoopback() || len(subnet.Mask) != 4 {
			continue
		}
		broadcast := net.IPv4(ip[0]|^subnet.Mask[0], ip[1]|^subnet.Mask[1], ip[2]|^subnet.Mask[2], ip[3]|^subnet.Mask[3])
		if broadcast.Equal(ip) {
			continue
		}
		if !destinations[broadcast.String()] {
			destinations[broadcast.String()] = true
			_, _ = udp.WriteToUDP(beacon, &net.UDPAddr{IP: broadcast, Port: lanPort})
		}
	}
	_, _ = udp.WriteToUDP(beacon, &net.UDPAddr{IP: net.IPv4bcast, Port: lanPort})
}

func (s *session) readDiscovery(udp *net.UDPConn, beacon []byte) {
	var data [512]byte
	for {
		n, source, err := udp.ReadFromUDP(data[:])
		if err != nil {
			return
		}
		if n == len(data) || source.Port != lanPort || !s.allowed(source.IP) {
			continue
		}
		var h header
		if json.Unmarshal(data[:n], &h) != nil || h.Op != protocol || !validID(h.ID) ||
			h.ID == s.id || h.Port <= 0 || h.Port > 65535 {
			continue
		}
		now := time.Now()
		address := net.JoinHostPort(source.IP.String(), strconv.Itoa(h.Port))
		s.mu.Lock()
		old, exists := s.lastSeen[h.ID]
		if !exists && len(s.lastSeen) >= maxPeers*2 {
			s.mu.Unlock()
			continue
		}
		connect := h.ID > s.id && s.peers[h.ID] == nil &&
			(!exists || now.After(old.retry) || old.address != address)
		if connect {
			old.retry = now.Add(4 * time.Second)
		}
		s.lastSeen[h.ID] = sighting{at: now, retry: old.retry, address: address}
		s.mu.Unlock()
		if !exists {
			_, _ = udp.WriteToUDP(beacon, source)
		}
		if connect {
			select {
			case s.tasks <- struct{}{}:
				go func() {
					defer func() { <-s.tasks }()
					s.connect(h.ID, address)
				}()
			default:
			}
		}
	}
}

func (s *session) connect(id, address string) {
	raw, err := (&net.Dialer{Timeout: 3 * time.Second}).DialContext(s.ctx, "tcp4", address)
	if err != nil {
		return
	}
	defer raw.Close()
	stop := context.AfterFunc(s.ctx, func() { _ = raw.Close() })
	defer stop()
	_ = raw.SetDeadline(time.Now().Add(5 * time.Second))
	w, _, err := authenticated(tls.Client(raw, clientTLS), s.password, s.id, id, s.port, true)
	if err != nil {
		return
	}
	if err := w.send(header{Op: "listen"}); err == nil {
		s.signals(id, address, w)
	}
}
