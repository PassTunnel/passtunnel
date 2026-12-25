/* What the starter writes to standard input, docs/WINDOWS_CONNECT_PROGRAM.md, "Input". */
#pragma once
#include <stdbool.h>
#include <stddef.h>

enum mode { SIGN_IN = 1, TUNNEL = 2 };
enum name { IN_PROTOCOL, IN_HOST, IN_PORT, IN_USER_GROUP, IN_GROUP, IN_USERNAME, IN_PASSWORD, IN_PIN, IN_ADDRESS, IN_COOKIE, IN_ADAPTER, IN_UDP, NAMES };
enum { LINE_MOST = 8192, LINES_MOST = 32, ANSWER_MOST = 4095 };

struct input {
	enum mode mode;
	char *values[NAMES];
	int lines;
};

enum input_state { INPUT_MORE, INPUT_COMPLETE, INPUT_BAD };

/* One line without its line feed. With INPUT_BAD, `bad` is the name of the line at fault, or null if that is no name of ours. */
enum input_state input_line(struct input *input, const char *line, size_t length, const char **bad);
void input_free(struct input *input);

/* A copy of these bytes with an end, or null if they are not UTF-8 or have control characters. */
char *copy_plain_utf8(const char *value, size_t length);
bool is_cookie(const char *value);
bool is_pin(const char *value);
/* IPv4 as four numbers without needless zeros, or IPv6 without brackets and zone. */
bool is_address(const char *value);
