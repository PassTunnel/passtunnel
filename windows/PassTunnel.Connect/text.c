#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "text.h"

/* Longer texts of a server are cut before anything is done with them. */
enum { INPUT_MOST = 64 * 1024, SECRETS_MOST = 8 };
static char *secrets[SECRETS_MOST];

void wipe(void *data, size_t size)
{
	volatile unsigned char *byte = data;
	while (size--)
		*byte++ = 0;
}

static void add(struct text *text, const char *piece, size_t length)
{
	if (text->is_broken)
		return;
	if (length > TEXT_MOST - text->length) {
		text->is_broken = true;
		return;
	}
	if (text->length + length + 1 > text->size) {
		size_t size = (text->length + length + 1) * 2;
		/* Not realloc(): what it leaves behind could have the cookie. */
		char *data = malloc(size);
		if (!data) {
			text->is_broken = true;
			return;
		}
		if (text->data) {
			memcpy(data, text->data, text->length);
			wipe(text->data, text->length);
			free(text->data);
		}
		text->data = data;
		text->size = size;
	}
	memcpy(text->data + text->length, piece, length);
	text->length += length;
	text->data[text->length] = 0;
}

void text_add(struct text *text, const char *piece)
{
	add(text, piece, strlen(piece));
}

void text_number(struct text *text, long long number)
{
	char digits[24];
	snprintf(digits, sizeof(digits), "%lld", number);
	text_add(text, digits);
}

void text_free(struct text *text)
{
	if (text->data)
		wipe(text->data, text->size);
	free(text->data);
	*text = (struct text){ 0 };
}

long utf8_next(const unsigned char **place)
{
	const unsigned char *at = *place;
	long character = *at;
	int i, more;

	(*place)++;
	if (character < 0x80)
		return character;
	if (character >= 0xc2 && character <= 0xdf)
		more = 1, character &= 0x1f;
	else if (character >= 0xe0 && character <= 0xef)
		more = 2, character &= 0x0f;
	else if (character >= 0xf0 && character <= 0xf4)
		more = 3, character &= 0x07;
	else
		return -1;
	/* The final NUL is no continuation, so this never reads past it. */
	for (i = 1; i <= more; i++) {
		if ((at[i] & 0xc0) != 0x80)
			return -1;
		character = character << 6 | (at[i] & 0x3f);
	}
	/* Too long a form, half of a pair, or out of range. */
	if ((more == 2 && character < 0x800) || (more == 3 && (character < 0x10000 || character > 0x10ffff)) || (character >= 0xd800 && character <= 0xdfff))
		return -1;
	*place += more;
	return character;
}

static size_t put_utf8(char *out, long character)
{
	if (character < 0x80) {
		out[0] = (char)character;
		return 1;
	}
	if (character < 0x800) {
		out[0] = (char)(0xc0 | character >> 6);
		out[1] = (char)(0x80 | (character & 0x3f));
		return 2;
	}
	if (character < 0x10000) {
		out[0] = (char)(0xe0 | character >> 12);
		out[1] = (char)(0x80 | (character >> 6 & 0x3f));
		out[2] = (char)(0x80 | (character & 0x3f));
		return 3;
	}
	out[0] = (char)(0xf0 | character >> 18);
	out[1] = (char)(0x80 | (character >> 12 & 0x3f));
	out[2] = (char)(0x80 | (character >> 6 & 0x3f));
	out[3] = (char)(0x80 | (character & 0x3f));
	return 4;
}

/* Marks that are not seen but turn text around or hide in it. */
static bool is_mark(long character)
{
	return character == 0x61c || character == 0xfeff || (character >= 0x200b && character <= 0x200f) || (character >= 0x202a && character <= 0x202e)
		|| (character >= 0x2060 && character <= 0x206f);
}

/* Without what nobody should see. The result is never longer than three times the text. */
static char *clean(const char *value, bool has_lines, size_t *length)
{
	const unsigned char *place = (const unsigned char *)value, *end = place + strnlen(value, INPUT_MOST);
	char *result = malloc((size_t)(end - place) * 3 + 1);
	size_t used = 0;

	if (!result)
		return NULL;
	while (place < end) {
		long character = utf8_next(&place);
		if (character == -1)
			character = 0xfffd;
		else if (character == '\n' && has_lines)
			;
		else if (character == '\r' || is_mark(character))
			continue;
		else if (character < 0x20 || (character >= 0x7f && character < 0xa0) || character == 0x2028 || character == 0x2029)
			character = ' ';
		used += put_utf8(result + used, character);
	}
	result[used] = 0;
	*length = used;
	return result;
}

void secret_add(const char *secret)
{
	size_t length;
	char *cleaned = clean(secret, false, &length);
	int i;

	if (!cleaned)
		return;
	for (i = 0; i < SECRETS_MOST && secrets[i]; i++)
		if (!strcmp(secrets[i], cleaned))
			break;
	if (length >= 4 && i < SECRETS_MOST && !secrets[i])
		secrets[i] = cleaned;
	else {
		wipe(cleaned, length);
		free(cleaned);
	}
}

void secret_forget_all(void)
{
	int i;
	for (i = 0; i < SECRETS_MOST && secrets[i]; i++) {
		wipe(secrets[i], strlen(secrets[i]));
		free(secrets[i]);
		secrets[i] = NULL;
	}
}

/* The longest secret that starts here. */
static size_t secret_at(const char *place)
{
	size_t longest = 0;
	int i;
	for (i = 0; i < SECRETS_MOST && secrets[i]; i++) {
		size_t length = strlen(secrets[i]);
		if (length > longest && !strncmp(place, secrets[i], length))
			longest = length;
	}
	return longest;
}

bool secret_is_in(const char *text)
{
	for (; *text; text++)
		if (secret_at(text))
			return true;
	return false;
}

static void put_character(struct text *text, long character)
{
	char escaped[16];
	if (character >= 0x20 && character < 0x7f && character != '"' && character != '\\') {
		escaped[0] = (char)character;
		add(text, escaped, 1);
		return;
	}
	if (character >= 0x10000)
		snprintf(escaped, sizeof(escaped), "\\u%04lx\\u%04lx", 0xd7c0 + (character >> 10), 0xdc00 + (character & 0x3ff));
	else
		snprintf(escaped, sizeof(escaped), "\\u%04lx", character);
	text_add(text, escaped);
}

void text_string(struct text *text, const char *value, size_t most, bool has_lines)
{
	size_t length = 0, count = 0;
	char *cleaned = value ? clean(value, has_lines, &length) : NULL;
	const unsigned char *place = (const unsigned char *)cleaned;

	if (!cleaned) {
		if (value)
			text->is_broken = true;
		text_add(text, "null");
		return;
	}
	text_add(text, "\"");
	while (*place && count < most) {
		size_t secret = secret_at((const char *)place);
		if (secret) {
			text_add(text, "[removed]");
			place += secret;
			count += 9;
			continue;
		}
		put_character(text, utf8_next(&place));
		count++;
	}
	text_add(text, "\"");
	wipe(cleaned, length);
	free(cleaned);
}
