/* Text that goes out: one JSON object for each line, ASCII only. Most of it comes from a server, so it is taken as hostile. */
#pragma once
#include <stdbool.h>
#include <stddef.h>

struct text {
	char *data;
	size_t length, size;
	bool is_broken; /* no memory, or longer than TEXT_MOST: nothing of it may be used */
};

enum { TEXT_MOST = 128 * 1024 - 1 };

void text_add(struct text *text, const char *piece);
void text_number(struct text *text, long long number);
/* A string in quotes, or null. Without control characters and marks that change the direction of text, without the secrets, and at most
 * `most` characters long. */
void text_string(struct text *text, const char *value, size_t most, bool has_lines);
void text_free(struct text *text);

/* From now on "[removed]" stands wherever the secret would. One of less than four bytes is ignored: it would be everywhere. */
void secret_add(const char *secret);
bool secret_is_in(const char *text);
void secret_forget_all(void);

/* The next character, or -1 for a byte that is not UTF-8. Moves on in both cases. The text has to end with NUL, and this is not to be called there. */
long utf8_next(const unsigned char **place);
/* Overwrites, also when the compiler thinks that nobody looks. */
void wipe(void *data, size_t size);
