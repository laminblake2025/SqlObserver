// The connector requests exactly one private remote listen address and forwards
// accepted streams to one administrator-configured TLS server without parsing TLS.
package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"math/rand/v2"
	"net"
	"net/netip"
	"os"
	"os/signal"
	"path/filepath"
	"regexp"
	"strconv"
	"syscall"
	"time"

	"golang.org/x/crypto/ssh"
	"golang.org/x/crypto/ssh/knownhosts"
)

type settings struct {
	jump, bind, upstream string
	client               *ssh.ClientConfig
	limit                int
	timeout, lifetime    time.Duration
}

func env(key, fallback string) string {
	if v, ok := os.LookupEnv(key); ok {
		return v
	}
	return fallback
}

func readSettings() (*settings, error) {
	hostPattern := regexp.MustCompile(`^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$`)
	jump, upstream := os.Getenv("SSH_HOST"), os.Getenv("UPSTREAM_HOST")
	if !hostPattern.MatchString(jump) || !hostPattern.MatchString(upstream) {
		return nil, errors.New("invalid SSH_HOST or UPSTREAM_HOST")
	}
	user := os.Getenv("SSH_USER")
	if !regexp.MustCompile(`^[a-z_][a-z0-9_-]{0,31}$`).MatchString(user) {
		return nil, errors.New("invalid SSH_USER")
	}
	ip, err := netip.ParseAddr(os.Getenv("SSH_PRIVATE_BIND_IP"))
	if err != nil || !ip.Is4() || (!ip.IsPrivate() && !ip.IsLoopback()) {
		return nil, errors.New("SSH_PRIVATE_BIND_IP must be private or loopback IPv4")
	}
	var jumpPort, bindPort, upstreamPort, limit, timeout, lifetime int
	for _, opt := range []struct {
		key           string
		dest          *int
		def, min, max int
	}{
		{"SSH_PORT", &jumpPort, 22, 1, 65535},
		{"SSH_PRIVATE_BIND_PORT", &bindPort, 8443, 1024, 65535},
		{"UPSTREAM_PORT", &upstreamPort, 443, 1, 65535},
		{"TUNNEL_MAX_CONNECTIONS", &limit, 16, 1, 256},
		{"TUNNEL_CONNECT_TIMEOUT_SECONDS", &timeout, 10, 1, 60},
		{"TUNNEL_CONNECTION_LIFETIME_SECONDS", &lifetime, 300, 10, 3600},
	} {
		value, err := strconv.Atoi(env(opt.key, strconv.Itoa(opt.def)))
		if err != nil || value < opt.min || value > opt.max {
			return nil, fmt.Errorf("invalid %s", opt.key)
		}
		*opt.dest = value
	}

	pem, err := os.ReadFile(env("SSH_KEY_FILE", "/run/secrets/tunnel_key"))
	if err != nil {
		return nil, errors.New("cannot read connector SSH key")
	}
	signer, err := ssh.ParsePrivateKey(pem)
	clear(pem)
	if err != nil {
		return nil, errors.New("invalid connector SSH key")
	}
	verifyHost, err := knownhosts.New(env("SSH_KNOWN_HOSTS_FILE", "/run/secrets/tunnel_hosts"))
	if err != nil {
		return nil, errors.New("invalid SSH known_hosts file")
	}
	algorithms := ssh.SupportedAlgorithms()
	return &settings{
		jump:     net.JoinHostPort(jump, strconv.Itoa(jumpPort)),
		bind:     net.JoinHostPort(ip.String(), strconv.Itoa(bindPort)),
		upstream: net.JoinHostPort(upstream, strconv.Itoa(upstreamPort)),
		client: &ssh.ClientConfig{
			User: user, Auth: []ssh.AuthMethod{ssh.PublicKeys(signer)}, HostKeyCallback: verifyHost,
			Config:            ssh.Config{KeyExchanges: algorithms.KeyExchanges, Ciphers: algorithms.Ciphers, MACs: algorithms.MACs},
			HostKeyAlgorithms: algorithms.HostKeys,
		},
		limit: limit, timeout: time.Duration(timeout) * time.Second, lifetime: time.Duration(lifetime) * time.Second,
	}, nil
}

func (cfg *settings) relay(ctx context.Context, incoming net.Conn) {
	defer incoming.Close()
	ctx, cancel := context.WithTimeout(ctx, cfg.lifetime)
	defer cancel()
	outgoing, err := (&net.Dialer{Timeout: cfg.timeout}).DialContext(ctx, "tcp", cfg.upstream)
	if err != nil {
		slog.Warn("upstream_connect_failed")
		return
	}
	defer outgoing.Close()
	stopClosing := context.AfterFunc(ctx, func() { outgoing.Close(); incoming.Close() })
	defer stopClosing()

	// Preserve TCP half-closes so a peer can finish reading after sending its request.
	copyStream := func(dst, src net.Conn) {
		if _, err := io.Copy(dst, src); err != nil {
			cancel()
			return
		}
		if half, ok := dst.(interface{ CloseWrite() error }); ok {
			_ = half.CloseWrite()
		}
	}
	reverseDone := make(chan struct{})
	go func() { defer close(reverseDone); copyStream(incoming, outgoing) }()
	copyStream(outgoing, incoming)
	<-reverseDone
}

func probeSSH(ctx context.Context, raw net.Conn, client *ssh.Client) {
	ticker := time.NewTicker(10 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			// Any authenticated reply confirms liveness, including "unsupported".
			_ = raw.SetDeadline(time.Now().Add(20 * time.Second))
			_, _, err := client.SendRequest("keepalive@openssh.com", true, nil)
			if err != nil {
				raw.Close()
				return
			}
			_ = raw.SetDeadline(time.Time{})
		}
	}
}

func stateFile() string { return env("TUNNEL_STATUS_FILE", "/tmp/sqlobserver-tunnel.status") }

func writeHeartbeat(path string) {
	tmp, err := os.CreateTemp(filepath.Dir(path), ".connector-health-")
	if err != nil {
		return
	}
	defer os.Remove(tmp.Name())
	_, writeErr := tmp.WriteString(strconv.FormatInt(time.Now().Unix(), 10))
	if closeErr := tmp.Close(); writeErr == nil && closeErr == nil {
		_ = os.Rename(tmp.Name(), path)
	}
}

func heartbeat(ctx context.Context) {
	ticker := time.NewTicker(time.Second)
	defer ticker.Stop()
	for {
		// Atomic replacement prevents the health probe observing a partially written time.
		writeHeartbeat(stateFile())
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

func (cfg *settings) session(ctx context.Context, slots chan struct{}) bool {
	raw, err := (&net.Dialer{Timeout: cfg.timeout}).DialContext(ctx, "tcp", cfg.jump)
	if err != nil {
		return false
	}
	defer raw.Close()
	stopClosing := context.AfterFunc(ctx, func() { raw.Close() })
	defer stopClosing()
	_ = raw.SetDeadline(time.Now().Add(cfg.timeout))
	conn, channels, requests, err := ssh.NewClientConn(raw, cfg.jump, cfg.client)
	if err != nil {
		slog.Warn("ssh_authentication_or_handshake_failed")
		return false
	}
	client := ssh.NewClient(conn, channels, requests)
	defer client.Close()
	listener, err := client.Listen("tcp4", cfg.bind)
	if err != nil {
		slog.Warn("ssh_forward_denied")
		return false
	}
	// Closing the entire session releases the listener, even for an unreachable peer.
	_ = raw.SetDeadline(time.Time{})
	online := time.Now()
	ctx, cancel := context.WithCancel(ctx)
	heartbeatDone := make(chan struct{})
	defer func() {
		cancel()
		<-heartbeatDone
		_ = os.Remove(stateFile())
	}()
	go func() { defer close(heartbeatDone); heartbeat(ctx) }()
	go probeSSH(ctx, raw, client)
	slog.Info("forward_ready")
	for {
		stream, err := listener.Accept()
		if err != nil {
			return time.Since(online) >= time.Minute
		}
		select {
		case slots <- struct{}{}:
			go func() { defer func() { <-slots }(); cfg.relay(ctx, stream) }()
		default:
			stream.Close()
			slog.Warn("connection_limit")
		}
	}
}

func run(ctx context.Context, cfg *settings) {
	backoff := time.Second
	slots := make(chan struct{}, cfg.limit)
	for ctx.Err() == nil {
		if cfg.session(ctx, slots) {
			backoff = time.Second
		}
		if ctx.Err() != nil {
			break
		}
		delay := backoff/2 + rand.N(backoff/2)
		slog.Warn("ssh_reconnecting", "delay_seconds", delay.Seconds())
		select {
		case <-ctx.Done():
			return
		case <-time.After(delay):
		}
		backoff = min(time.Minute, 2*backoff)
	}
}

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--healthcheck" {
		b, err := os.ReadFile(stateFile())
		stamp, parseErr := strconv.ParseInt(string(b), 10, 64)
		age := time.Now().Unix() - stamp
		if err != nil || parseErr != nil || age < 0 || age >= 5 {
			os.Exit(1)
		}
		return
	}
	slog.SetDefault(slog.New(slog.NewJSONHandler(os.Stdout, nil)))
	cfg, err := readSettings()
	if err != nil {
		slog.Error("startup_failed", "reason", err.Error())
		os.Exit(1)
	}
	_ = os.Remove(stateFile())
	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGTERM, syscall.SIGINT)
	defer stop()
	run(ctx, cfg)
}
