#include <stdlib.h>
#include <string.h>
#include "input.h"
#include "settings.h"
#include "text.h"

static bool is_letter_or_digit(char c)
{
	return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}

char *copy_plain_utf8(const char *value, size_t length)
{
	char *result = malloc(length + 1);
	const unsigned char *place = (const unsigned char *)result, *end = place + length;

	if (!result)
		return NULL;
	memcpy(result, value, length);
	result[length] = 0;
	while (place < end) {
		long character = utf8_next(&place);
		if (character < 0x20 || (character >= 0x7f && character < 0xa0)) {
			wipe(result, length);
			free(result);
			return NULL;
		}
	}
	return result;
}

static bool is_short(const char *value)
{
	return strlen(value) <= 255;
}

static bool is_protocol(const char *value)
{
	return !strcmp(value, "anyconnect");
}

bool is_address(const char *value)
{
	unsigned char bytes[16];
	return network_address(value, bytes) != 0;
}

static bool is_host(const char *value)
{
	size_t length = strlen(value), label = 0;
	const char *c, *last;

	if (is_address(value))
		return true;
	if (length > 253)
		return false;
	for (c = value; *c; c++) {
		if (*c == '.') {
			if (!label || c[-1] == '-')
				return false;
			label = 0;
			continue;
		}
		if ((!is_letter_or_digit(*c) && *c != '_' && (*c != '-' || !label)) || ++label > 63)
			return false;
	}
	/* If the last part is a number, 7 or 0x7, Windows reads the whole as an address of another form. */
	last = c - label;
	return label && c[-1] != '-' && strspn(last, "0123456789") != label
		&& (last[0] != '0' || (last[1] | 0x20) != 'x' || strspn(last + 2, "0123456789abcdefABCDEF") != label - 2);
}

static bool is_port(const char *value)
{
	size_t length = strlen(value);
	return length <= 5 && value[0] != '0' && strspn(value, "0123456789") == length && atoi(value) <= 65535;
}

static bool is_user_group(const char *value)
{
	const char *c;
	for (c = value; *c; c++)
		if (!is_letter_or_digit(*c) && !strchr("-_.~/", *c))
			return false;
	return is_short(value) && value[0] != '/' && !strstr(value, "..");
}

static bool is_password(const char *value)
{
	return strlen(value) <= ANSWER_MOST;
}

bool is_pin(const char *value)
{
	const char *key = value + 11;
	size_t i;
	if (strncmp(value, "pin-sha256:", 11) || strlen(key) != 44 || key[43] != '=')
		return false;
	for (i = 0; i < 43; i++)
		if (!is_letter_or_digit(key[i]) && key[i] != '+' && key[i] != '/')
			return false;
	/* 32 bytes leave two bits of the last character empty. */
	return strchr("AEIMQUYcgkosw048", key[42]) != NULL;
}

bool is_cookie(const char *value)
{
	size_t length = strlen(value);
	const char *c;
	for (c = value; *c; c++)
		if (*c <= ' ' || *c > '~' || strchr("\"',;\\", *c))
			return false;
	return length >= 8 && length <= 4096;
}

static bool is_yes_or_no(const char *value)
{
	return !strcmp(value, "yes") || !strcmp(value, "no");
}

static const struct {
	const char *name;
	int modes, needed;
	bool (*is_right)(const char *value);
} lines[NAMES] = {
	[IN_PROTOCOL] = { "protocol", SIGN_IN | TUNNEL, SIGN_IN | TUNNEL, is_protocol },
	[IN_HOST] = { "host", SIGN_IN | TUNNEL, SIGN_IN | TUNNEL, is_host },
	[IN_PORT] = { "port", SIGN_IN | TUNNEL, SIGN_IN | TUNNEL, is_port },
	[IN_USER_GROUP] = { "user_group", SIGN_IN, 0, is_user_group },
	[IN_GROUP] = { "group", SIGN_IN, 0, is_short },
	[IN_USERNAME] = { "username", SIGN_IN, 0, is_short },
	[IN_PASSWORD] = { "password", SIGN_IN, SIGN_IN, is_password },
	[IN_PIN] = { "pin", SIGN_IN | TUNNEL, TUNNEL, is_pin },
	[IN_ADDRESS] = { "address", TUNNEL, TUNNEL, is_address },
	[IN_COOKIE] = { "cookie", TUNNEL, TUNNEL, is_cookie },
	[IN_ADAPTER] = { "adapter", TUNNEL, TUNNEL, is_short },
	[IN_UDP] = { "udp", TUNNEL, 0, is_yes_or_no },
};

enum input_state input_line(struct input *input, const char *line, size_t length, const char **bad)
{
	const char *value = memchr(line, '=', length);
	size_t name_length = value ? (size_t)(value - line) : 0, value_length;
	int i;

	*bad = NULL;
	if (!length) {
		for (i = 0; i < NAMES; i++)
			if (lines[i].needed & input->mode && !input->values[i]) {
				*bad = lines[i].name;
				return INPUT_BAD;
			}
		return INPUT_COMPLETE;
	}
	if (!value || ++input->lines > LINES_MOST)
		return INPUT_BAD;
	for (i = 0; i < NAMES; i++)
		if (lines[i].modes & input->mode && strlen(lines[i].name) == name_length && !memcmp(lines[i].name, line, name_length))
			break;
	if (i == NAMES)
		return INPUT_BAD;
	*bad = lines[i].name;
	value++;
	value_length = length - name_length - 1;
	if (input->values[i] || !value_length || length > LINE_MOST)
		return INPUT_BAD;
	input->values[i] = copy_plain_utf8(value, value_length);
	if (!input->values[i] || !lines[i].is_right(input->values[i]))
		return INPUT_BAD;
	*bad = NULL;
	return INPUT_MORE;
}

void input_free(struct input *input)
{
	int i;
	for (i = 0; i < NAMES; i++) {
		if (input->values[i])
			wipe(input->values[i], strlen(input->values[i]));
		free(input->values[i]);
		input->values[i] = NULL;
	}
}
