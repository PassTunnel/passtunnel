/* What the program needs of Windows. The tests have the same for Linux (Tests/windows/connect/system-linux.c). */
#pragma once
#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#else
#include <netdb.h>
#include <sys/socket.h>
#endif
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include "openconnect.h"

#ifdef _WIN32
typedef SOCKET command_socket;
#else
typedef int command_socket;
#endif

/* Before anything else. Null, or what did not work. */
const char *system_start(void);
/* Ends the program at once, whatever its other threads do. */
_Noreturn void system_exit(int code);

/* Bytes read, 0 at the end or after an error. */
int system_read(char *buffer, int size);
void system_write(const char *data, size_t length);

/* Milliseconds that only go forward. */
int64_t system_now(void);
void system_sleep(int milliseconds);
bool system_run(void (*start)(void));

/* One lock for the state of the program, and a second one for its output. */
enum lock { STATE, OUTPUT, LOCKS };
void system_lock(enum lock lock);
void system_unlock(enum lock lock);
/* With STATE locked. */
void system_wait_for_change(void);
void system_change(void);

void system_command(command_socket socket, char command);
bool system_is_tcp(int socket);

enum trust { TRUSTED, UNKNOWN_ISSUER, WRONG_NAME, EXPIRED, REVOKED, OTHER_PROBLEM };
struct judgement {
	enum trust trust;
	unsigned long error;
	char subject[1024], issuer[1024]; /* UTF-8, empty if unknown */
};
/* What the system says about the certificate the library has just got. Without `host`, only the names in it. */
void system_judge(struct openconnect_info *vpn, const char *host, struct judgement *judgement);
