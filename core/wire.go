package main

import (
	"bufio"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"math/big"
	"net"
	"time"

	spake2 "github.com/backkem/spake2-go"
)

const protocol = "lightclip-lan-4"
const maxFrame = 24 << 20
const controlLimit = 4096

var errProtocol = errors.New("invalid protocol message")
var errAuth = errors.New("password authentication failed")

type stamp struct {
	Time int64  `json:"time"`
	From string `json:"from"`
}

func (s stamp) newer(t stamp) bool {
	return s.Time > t.Time || s.Time == t.Time && s.From > t.From
}

func (s stamp) valid() bool {
	// Allow clock skew without letting an invalid future date pin the group indefinitely.
	return s.Time > 0 && s.Time <= time.Now().Add(24*time.Hour).UnixMicro() && validID(s.From)
}

func validID(id string) bool {
	if len(id) != 32 {
		return false
	}
	_, err := hex.DecodeString(id)
	return err == nil
}

type header struct {
	Op    string `json:"op"`
	ID    string `json:"id,omitempty"`
	Port  int    `json:"port,omitempty"`
	Stamp stamp  `json:"stamp,omitempty"`
	Kind  string `json:"kind,omitempty"`
}

type wire struct {
	net.Conn
	in *bufio.Reader
}

func (w wire) send(value any) error {
	data, err := json.Marshal(value)
	if err != nil {
		return err
	}
	return sendFrame(w, data)
}

func (w wire) receive(value any, limit int) error {
	data, err := readFrame(w.in, limit)
	if err != nil {
		return err
	}
	return json.Unmarshal(data, value)
}

func sendFrame(w io.Writer, data []byte) error {
	if len(data) == 0 || len(data) > maxFrame {
		return errProtocol
	}
	var size [4]byte
	binary.BigEndian.PutUint32(size[:], uint32(len(data)))
	if _, err := w.Write(size[:]); err != nil {
		return err
	}
	_, err := w.Write(data)
	return err
}

func readFrame(r io.Reader, limit int) ([]byte, error) {
	var size [4]byte
	if _, err := io.ReadFull(r, size[:]); err != nil {
		return nil, err
	}
	n := binary.BigEndian.Uint32(size[:])
	if n == 0 || n > uint32(limit) {
		return nil, errProtocol
	}
	data := make([]byte, int(n))
	_, err := io.ReadFull(r, data)
	return data, err
}

func newTLS() (*tls.Config, error) {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return nil, err
	}
	now := time.Now()
	template := &x509.Certificate{
		SerialNumber: big.NewInt(1), NotBefore: now.Add(-time.Hour), NotAfter: now.AddDate(1, 0, 0),
		KeyUsage: x509.KeyUsageDigitalSignature,
	}
	der, err := x509.CreateCertificate(rand.Reader, template, template, &key.PublicKey, key)
	if err != nil {
		return nil, err
	}
	return &tls.Config{
		MinVersion: tls.VersionTLS13, NextProtos: []string{protocol}, SessionTicketsDisabled: true,
		Certificates: []tls.Certificate{{Certificate: [][]byte{der}, PrivateKey: key}},
	}, nil
}

var clientTLS = &tls.Config{
	MinVersion: tls.VersionTLS13, NextProtos: []string{protocol},
	// Peer identity is authenticated by SPAKE2 bound to the TLS exporter below.
	InsecureSkipVerify: true,
}

func authenticated(t *tls.Conn, password []byte, own, expected string, port int, client bool) (wire, header, error) {
	w := wire{t, bufio.NewReaderSize(t, 4096)}
	var remote header
	if err := t.Handshake(); err != nil {
		return w, remote, err
	}
	state := t.ConnectionState()
	if state.NegotiatedProtocol != protocol {
		return w, remote, errProtocol
	}
	label, err := state.ExportKeyingMaterial("EXPORTER-LightClip-PAKE-v4", nil, 32)
	if err != nil {
		return w, remote, err
	}
	ownHello := header{Op: "hello", ID: own, Port: port}
	options := spake2.DefaultOptions()
	options.AAD = label
	validHello := func(h header) bool {
		return h.Op == "hello" && h.ID != own && validID(h.ID) && h.Port > 0 && h.Port <= 65535
	}
	readPoint := func() ([]byte, error) {
		point, err := readFrame(w.in, 65)
		if err != nil {
			return nil, err
		}
		x, _ := elliptic.Unmarshal(elliptic.P256(), point)
		if x == nil {
			return nil, errAuth
		}
		return point, nil
	}
	if client {
		if err := w.send(ownHello); err != nil {
			return w, remote, err
		}
		if err := w.receive(&remote, controlLimit); err != nil || !validHello(remote) || remote.ID != expected {
			return w, remote, errAuth
		}
		options.IdentityA, options.IdentityB = []byte(own), []byte(remote.ID)
		pake := spake2.NewClient(password, options)
		first, err := pake.Start()
		if err != nil {
			return w, remote, err
		}
		if err := sendFrame(w, first); err != nil {
			return w, remote, err
		}
		second, err := readPoint()
		if err != nil {
			return w, remote, err
		}
		proof, err := pake.Finish(second)
		if err != nil {
			return w, remote, err
		}
		if err := sendFrame(w, proof); err != nil {
			return w, remote, err
		}
		answer, err := readFrame(w.in, 32)
		if err != nil || pake.Verify(answer) != nil {
			return w, remote, errAuth
		}
		return w, remote, nil
	}
	if err := w.receive(&remote, controlLimit); err != nil || !validHello(remote) {
		return w, remote, errAuth
	}
	if err := w.send(ownHello); err != nil {
		return w, remote, err
	}
	options.IdentityA, options.IdentityB = []byte(remote.ID), []byte(own)
	pake := spake2.NewServer(password, options)
	first, err := readPoint()
	if err != nil {
		return w, remote, err
	}
	second, err := pake.Exchange(first)
	if err != nil {
		return w, remote, err
	}
	if err := sendFrame(w, second); err != nil {
		return w, remote, err
	}
	proof, err := readFrame(w.in, 32)
	if err != nil {
		return w, remote, err
	}
	answer, err := pake.Confirm(proof)
	if err != nil {
		return w, remote, errAuth
	}
	return w, remote, sendFrame(w, answer)
}
