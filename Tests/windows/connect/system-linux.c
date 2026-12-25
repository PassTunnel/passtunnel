/* windows/PassTunnel.Connect/system.h for Linux, so that the program can be tried without Windows. Never shipped. */
#include "system.h"
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <time.h>
#include <unistd.h>

static pthread_mutex_t locks[LOCKS] = { PTHREAD_MUTEX_INITIALIZER, PTHREAD_MUTEX_INITIALIZER };
static pthread_cond_t changed = PTHREAD_COND_INITIALIZER;

const char *system_start(void)
{
	return NULL;
}

_Noreturn void system_exit(int code)
{
	_exit(code);
}

int system_read(char *buffer, int size)
{
	ssize_t count = read(0, buffer, (size_t)size);
	return count > 0 ? (int)count : 0;
}

void system_write(const char *data, size_t length)
{
	ssize_t count;
	while (length && (count = write(1, data, length)) > 0) {
		data += count;
		length -= (size_t)count;
	}
}

int64_t system_now(void)
{
	struct timespec now;
	clock_gettime(CLOCK_MONOTONIC, &now);
	return (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000;
}

void system_sleep(int milliseconds)
{
	usleep((useconds_t)milliseconds * 1000);
}

static void *run(void *start)
{
	((void (*)(void))start)();
	return NULL;
}

bool system_run(void (*start)(void))
{
	pthread_t thread;
	return !pthread_create(&thread, NULL, run, (void *)start);
}

void system_lock(enum lock lock)
{
	pthread_mutex_lock(&locks[lock]);
}

void system_unlock(enum lock lock)
{
	pthread_mutex_unlock(&locks[lock]);
}

void system_wait_for_change(void)
{
	pthread_cond_wait(&changed, &locks[STATE]);
}

void system_change(void)
{
	pthread_cond_broadcast(&changed);
}

void system_command(command_socket socket, char command)
{
	if (write(socket, &command, 1) != 1)
		return;
}

bool system_is_tcp(int socket)
{
	int type = 0;
	socklen_t size = sizeof(type);
	return !getsockopt(socket, SOL_SOCKET, SO_TYPE, &type, &size) && type == SOCK_STREAM;
}

/* The test says what Windows would have said. */
void system_judge(struct openconnect_info *vpn, const char *host, struct judgement *judgement)
{
	const char *trust = getenv("TEST_TRUST");
	(void)vpn;
	*judgement = (struct judgement){ .trust = trust && host ? (enum trust)atoi(trust) : TRUSTED, .subject = "subject", .issuer = "issuer" };
	judgement->error = judgement->trust == TRUSTED ? 0 : 0x800b0109;
}
