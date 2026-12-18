package main

import (
	"bufio"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"sync/atomic"
)

type message struct {
	Op         string   `json:"op"`
	Password   string   `json:"password"`
	Generation int      `json:"generation"`
	Kind       string   `json:"kind"`
	Paths      []string `json:"paths"`
}

type event struct {
	Event      string   `json:"event"`
	State      string   `json:"state,omitempty"`
	ID         string   `json:"id,omitempty"`
	Generation int      `json:"generation"`
	Peers      int      `json:"peers"`
	Message    string   `json:"message,omitempty"`
	Kind       string   `json:"kind,omitempty"`
	Paths      []string `json:"paths,omitempty"`
}

func main() {
	folder := os.Getenv("LIGHTCLIP_DATA")
	if folder == "" {
		base, err := os.UserCacheDir()
		if err != nil {
			fmt.Fprintln(os.Stderr, "LightClip cache directory unavailable")
			os.Exit(1)
		}
		folder = filepath.Join(base, "LightClip LAN")
	}
	var writer sync.Mutex
	var revision atomic.Uint64
	encoder := json.NewEncoder(os.Stdout)
	write := func(e event) {
		writer.Lock()
		defer writer.Unlock()
		_ = encoder.Encode(e)
	}
	scan := bufio.NewScanner(os.Stdin)
	scan.Buffer(make([]byte, 4096), 24<<20)
	var active *session
	defer func() {
		if active != nil {
			active.close()
		}
	}()
	for scan.Scan() {
		var m message
		if json.Unmarshal(scan.Bytes(), &m) != nil {
			continue
		}
		switch m.Op {
		case "join":
			if len(m.Password) == 0 || len(m.Password) > 128 {
				write(event{Event: "status", State: "invalid", Message: "请输入 1 至 128 字节的群组密码"})
				continue
			}
			token := revision.Add(1)
			if active != nil {
				active.close()
				active = nil
			}
			udp, err := broadcastSocket(lanPort)
			if err != nil {
				write(event{Event: "status", State: "retry", Message: "局域网发现端口暂时不可用"})
				continue
			}
			s, err := newSession(m.Password, folder, func(e event) {
				writer.Lock()
				defer writer.Unlock()
				if revision.Load() == token {
					_ = encoder.Encode(e)
				}
			})
			if err != nil {
				_ = udp.Close()
				write(event{Event: "status", State: "retry", Message: "暂时无法建立连接或打开缓存目录"})
				continue
			}
			active = s
			s.udp = udp
			s.emit(event{Event: "status", State: "joined", Message: "已加入群组 · 正在寻找同密码设备"})
			go s.serve()
			go s.discover(udp)
		case "leave":
			revision.Add(1)
			if active != nil {
				active.close()
				active = nil
			}
			write(event{Event: "status", State: "left", Message: "尚未加入群组"})
		case "invalidate":
			if active != nil {
				active.invalidate(m.Generation)
			}
		case "publish":
			if active == nil {
				write(event{Event: "captured", Generation: m.Generation})
			} else {
				active.publish(m.Generation, m.Kind, m.Paths)
			}
		}
	}
}
