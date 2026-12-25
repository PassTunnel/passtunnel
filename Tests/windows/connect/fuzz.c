/* Anything at all as input, as text of a server and as its settings. What comes out has to be one JSON value in ASCII, without the secret. */
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "input.h"
#include "settings.h"
#include "text.h"

#define SECRET "geheim-42"
#define CHECK(condition) do { if (!(condition)) abort(); } while (0)

static const char *skip_value(const char *c);

static const char *skip_string(const char *c)
{
	int i;
	CHECK(*c++ == '"');
	for (; *c != '"'; c++) {
		CHECK(*c >= 0x20 && *c < 0x7f);
		if (*c != '\\')
			continue;
		/* The program writes no other escape. */
		CHECK(*++c == 'u');
		for (i = 0; i < 4; i++)
			CHECK(strchr("0123456789abcdef", *++c) && *c);
	}
	return c + 1;
}

static const char *skip_list(const char *c, char end, int has_keys)
{
	if (*c == end)
		return c + 1;
	for (;;) {
		if (has_keys) {
			c = skip_string(c);
			CHECK(*c++ == ':');
		}
		c = skip_value(c);
		if (*c == end)
			return c + 1;
		CHECK(*c++ == ',');
	}
}

static const char *skip_value(const char *c)
{
	if (*c == '{')
		return skip_list(c + 1, '}', 1);
	if (*c == '[')
		return skip_list(c + 1, ']', 0);
	if (*c == '"')
		return skip_string(c);
	if (!strncmp(c, "true", 4) || !strncmp(c, "null", 4))
		return c + 4;
	if (!strncmp(c, "false", 5))
		return c + 5;
	CHECK(*c >= '0' && *c <= '9');
	return c + strspn(c, "0123456789");
}

static void check(const struct text *text)
{
	CHECK(!text->is_broken && text->length == strlen(text->data) && text->length <= TEXT_MOST);
	CHECK(!*skip_value(text->data));
	CHECK(!strstr(text->data, SECRET));
}

/* The next line of the data as a string of its own, so that reading past it is seen. */
static char *take(const char **data, const char *end)
{
	const char *stop = memchr(*data, '\n', (size_t)(end - *data));
	size_t length = (size_t)((stop ? stop : end) - *data);
	char *result = malloc(length + 1);
	CHECK(result);
	memcpy(result, *data, length);
	result[length] = 0;
	*data = stop ? stop + 1 : end;
	return result;
}

static void try_input(enum mode mode, const char *data, const char *end)
{
	struct input input = { .mode = mode };
	enum input_state state = INPUT_MORE;
	const char *bad;
	while (state == INPUT_MORE && data < end) {
		const char *stop = memchr(data, '\n', (size_t)(end - data));
		size_t length = (size_t)((stop ? stop : end) - data);
		char *line = malloc(length ? length : 1);
		CHECK(line);
		memcpy(line, data, length);
		state = input_line(&input, line, length, &bad);
		free(line);
		data = stop ? stop + 1 : end;
	}
	if (state == INPUT_COMPLETE) {
		CHECK(input.values[IN_HOST] && input.values[IN_PORT] && atoi(input.values[IN_PORT]) > 0 && atoi(input.values[IN_PORT]) < 65536);
		CHECK(!strpbrk(input.values[IN_HOST], "/@#?[] \r\n"));
		CHECK(mode == SIGN_IN ? input.values[IN_PASSWORD] != NULL : input.values[IN_COOKIE] && input.values[IN_PIN] && input.values[IN_ADDRESS] && input.values[IN_ADAPTER]);
	}
	input_free(&input);
}

static void try_text(const char *data, const char *end, bool has_lines)
{
	struct text text = { 0 };
	char *value = malloc((size_t)(end - data) + 1);
	CHECK(value);
	memcpy(value, data, (size_t)(end - data));
	value[end - data] = 0;
	text_string(&text, value, 2048, has_lines);
	check(&text);
	CHECK(text.length <= 2 + (2048 + 9) * 12);
	CHECK(has_lines || !strstr(text.data, "\\u000a"));
	text_free(&text);
	free(value);
}

/* A line is one setting; its first character says which. */
static void try_settings(const char *data, const char *end)
{
	enum { LINES = 4096 };
	static char *lines[LINES];
	static struct oc_split_include routes[LINES];
	static struct oc_vpn_option headers[LINES];
	struct oc_ip_info info = { 0 };
	struct oc_vpn_option *options = NULL;
	struct text text = { 0 };
	const char *problem;
	char *banner;
	int count = 0, dns = 0, i;

	while (data < end && count < LINES) {
		char *line = lines[count] = take(&data, end), *value = *line ? line + 1 : line, *equals;
		struct oc_split_include *route = &routes[count];
		struct oc_vpn_option *header = &headers[count++];
		route->route = value;
		switch (*line) {
		case 'a': info.addr = value; break;
		case 'm': info.netmask = value; break;
		case 's': info.domain = value; break;
		case 'd': if (dns < 3) info.dns[dns++] = value; break;
		case 'i': route->next = info.split_includes; info.split_includes = route; break;
		case 'e': route->next = info.split_excludes; info.split_excludes = route; break;
		case 'n': route->next = info.split_dns; info.split_dns = route; break;
		case 'h':
			equals = strchr(value, '=');
			if (equals)
				*equals = 0;
			header->option = value;
			header->value = equals ? equals + 1 : value;
			header->next = options;
			options = header;
		}
	}
	text_add(&text, "{");
	problem = settings_describe(&text, &info, options);
	text_add(&text, "}");
	if (!problem) {
		check(&text);
		CHECK(!strstr(text.data, "\"exclude\":[\"0.0.0.0/0\""));
	}
	text_free(&text);
	banner = settings_banner(options);
	if (banner)
		try_text(banner, banner + strlen(banner), true);
	free(banner);
	for (i = 0; i < count; i++)
		free(lines[i]);
}

int LLVMFuzzerTestOneInput(const uint8_t *data, size_t size)
{
	const char *start = (const char *)data, *end = start + size;
	static bool is_ready;
	if (!is_ready) {
		secret_add(SECRET);
		is_ready = true;
	}
	if (!size)
		return 0;
	switch (*start++) {
	case '1': try_input(SIGN_IN, start, end); break;
	case '2': try_input(TUNNEL, start, end); break;
	case '3': try_text(start, end, false); break;
	case '4': try_text(start, end, true); break;
	case '5': try_settings(start, end); break;
	}
	return 0;
}
