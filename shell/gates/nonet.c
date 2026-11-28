// nonet.so — pulls the network cable for one process tree (workspace-80vp3).
//
// Loaded with LD_PRELOAD, it refuses every attempt to reach an address that is not this
// computer (127.0.0.1 / ::1): connect(), sendto(), sendmsg() and sendmmsg() fail with
// ENETUNREACH, exactly as they do with no network, and looking up a host NAME fails with
// EAI_AGAIN. Each refusal is appended to the file named by NONET_LOG as
// "<process> <call> <what>". Local sockets (the X server, the app's own control channel,
// CDP on 127.0.0.1) work as usual.
//
// Used by gates/probe-documents.mjs --offline, where a network namespace is not available.
// Build: gcc -shared -fPIC -O2 -o nonet.so nonet.c -ldl
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/in.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/socket.h>
#include <unistd.h>

static int outside(const struct sockaddr *a) {
  if (!a) return 0;
  if (a->sa_family == AF_INET) {
    const struct sockaddr_in *s = (const struct sockaddr_in *)a;
    uint32_t ip = ntohl(s->sin_addr.s_addr);
    return ip != 0x7f000001u && ip != 0; // 0.0.0.0 means "this host" to connect()
  }
  if (a->sa_family == AF_INET6) {
    const struct sockaddr_in6 *s = (const struct sockaddr_in6 *)a;
    if (IN6_IS_ADDR_LOOPBACK(&s->sin6_addr) || IN6_IS_ADDR_UNSPECIFIED(&s->sin6_addr)) return 0;
    if (IN6_IS_ADDR_V4MAPPED(&s->sin6_addr)) {
      uint32_t ip;
      memcpy(&ip, &s->sin6_addr.s6_addr[12], 4);
      return ntohl(ip) != 0x7f000001u;
    }
    return 1;
  }
  return 0; // AF_UNIX, AF_NETLINK, AF_UNSPEC (a UDP "disconnect")
}

static void write_line(const char *call, const char *what) {
  const char *file = getenv("NONET_LOG");
  if (!file) return;
  char comm[64] = "?";
  int c = open("/proc/self/comm", O_RDONLY | O_CLOEXEC);
  if (c >= 0) {
    ssize_t n = read(c, comm, sizeof comm - 1);
    if (n > 0) { comm[n] = 0; if (comm[n - 1] == '\n') comm[n - 1] = 0; }
    close(c);
  }
  char line[400];
  int n = snprintf(line, sizeof line, "%s %s %s\n", comm, call, what);
  if (n > (int)sizeof line - 1) n = (int)sizeof line - 1;
  int fd = open(file, O_WRONLY | O_APPEND | O_CREAT | O_CLOEXEC, 0600);
  if (fd >= 0) { if (write(fd, line, (size_t)n) < 0) { /* nothing to do */ } close(fd); }
}

static void note(const char *call, const struct sockaddr *a) {
  int port = a->sa_family == AF_INET ? ntohs(((const struct sockaddr_in *)a)->sin_port)
                                     : ntohs(((const struct sockaddr_in6 *)a)->sin6_port);
  char what[48];
  snprintf(what, sizeof what, "%s port %d", a->sa_family == AF_INET ? "ipv4" : "ipv6", port);
  write_line(call, what);
}

// Names: the C library's own resolver talks to the name server from inside libc, where
// connect() cannot be interposed — so the lookup itself is refused here. Numeric addresses
// and "localhost" need no name server and pass.
int getaddrinfo(const char *node, const char *service, const struct addrinfo *hints, struct addrinfo **res) {
  static int (*real)(const char *, const char *, const struct addrinfo *, struct addrinfo **);
  if (!real) real = dlsym(RTLD_NEXT, "getaddrinfo");
  unsigned char buf[sizeof(struct in6_addr)];
  if (node && strcasecmp(node, "localhost") != 0 &&
      inet_pton(AF_INET, node, buf) != 1 && inet_pton(AF_INET6, node, buf) != 1) {
    write_line("getaddrinfo", node);
    return EAI_AGAIN;
  }
  return real(node, service, hints, res);
}

int connect(int fd, const struct sockaddr *a, socklen_t len) {
  static int (*real)(int, const struct sockaddr *, socklen_t);
  if (!real) real = dlsym(RTLD_NEXT, "connect");
  if (outside(a)) { note("connect", a); errno = ENETUNREACH; return -1; }
  return real(fd, a, len);
}

ssize_t sendto(int fd, const void *buf, size_t n, int flags, const struct sockaddr *a, socklen_t len) {
  static ssize_t (*real)(int, const void *, size_t, int, const struct sockaddr *, socklen_t);
  if (!real) real = dlsym(RTLD_NEXT, "sendto");
  if (outside(a)) { note("sendto", a); errno = ENETUNREACH; return -1; }
  return real(fd, buf, n, flags, a, len);
}

ssize_t sendmsg(int fd, const struct msghdr *m, int flags) {
  static ssize_t (*real)(int, const struct msghdr *, int);
  if (!real) real = dlsym(RTLD_NEXT, "sendmsg");
  if (m && outside((const struct sockaddr *)m->msg_name)) {
    note("sendmsg", (const struct sockaddr *)m->msg_name); errno = ENETUNREACH; return -1;
  }
  return real(fd, m, flags);
}

int sendmmsg(int fd, struct mmsghdr *v, unsigned int n, int flags) {
  static int (*real)(int, struct mmsghdr *, unsigned int, int);
  if (!real) real = dlsym(RTLD_NEXT, "sendmmsg");
  for (unsigned int i = 0; v && i < n; i++) {
    if (outside((const struct sockaddr *)v[i].msg_hdr.msg_name)) {
      note("sendmmsg", (const struct sockaddr *)v[i].msg_hdr.msg_name); errno = ENETUNREACH; return -1;
    }
  }
  return real(fd, v, n, flags);
}
