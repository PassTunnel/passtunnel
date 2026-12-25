/* Signs in to a Cisco AnyConnect server, or carries its tunnel. docs/WINDOWS_CONNECT_PROGRAM.md says how it is used and what it answers.
 *
 * The thread that runs main() is the library's. Two others watch: one reads standard input, whose end stops everything, and one looks at the clock.
 * A sign-in changes nothing, so any thread ends it by ending the program. A tunnel is ended by the library's thread, which tells the server, and
 * only if that takes too long by the clock.
 */
#include "system.h"
#include <errno.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#ifndef _WIN32
#include <strings.h>
#endif
#include "input.h"
#include "settings.h"
#include "text.h"

#define CONTRACT 1
#define PROGRAM "1.0.0"
/* In the library's own header only: a field for the second of two passwords. */
#define SECOND_AUTH 0x8000

enum { REQUESTED_CODE = 0, ENDED_CODE = 1, BAD_INPUT_CODE = 64, INTERNAL_CODE = 70 };
enum {
	SECONDS = 1000,
	INPUT_TIME = 10 * SECONDS,
	SIGN_IN_TIME = 60 * SECONDS,
	ANSWER_TIME = 300 * SECONDS,
	CONNECT_TIME = 60 * SECONDS,
	RECONNECT_TIME = 90 * SECONDS,
	GOODBYE_TIME = 3 * SECONDS,
	LAST_WORD_TIME = 2 * SECONDS,
	QUESTIONS_EVERY = 30, /* seconds; a peer that is silent twice as long is gone */
	FORMS_MOST = 10,
	EMPTY_FORMS_MOST = 3,
	MESSAGES_MOST = 20,
	GROUPS_MOST = 64,
	MESSAGE_LENGTH = 2048,
	NAME_LENGTH = 255,
	LOG_LENGTH = 1024,
	LOG_LINES = 1000, /* in a minute */
	SETTINGS_MOST = 100 * 1024 /* bytes, so that `up` stays below its limit with the banner in it */
};

static struct openconnect_info *vpn;
static struct input input;
static command_socket commands;

/* With STATE locked. */
static struct {
	bool is_input_complete, wants_code;
	char *code;
	int64_t deadline; /* 0: none */
	const char *deadline_reason;
	const char *stop_reason; /* a tunnel that is being ended */
	int64_t goodbye_until, exit_at;
	bool counts_traffic;
} state;

/* With OUTPUT locked. */
static bool has_ended;
static int64_t log_minute;
static int log_lines, log_dropped;

/* Of the library's thread alone. */
static struct {
	int forms, empty_forms, messages;
	bool has_group, password_sent, code_sent;
	const char *last_sent;
	char *last_message, *last_field; /* of the form that got the password */
} sign_in = { .last_sent = "none" };

static struct {
	bool is_encrypted, is_first_request_over, wants_certificate, has_other_settings, server_ended, has_said_goodbye, is_refused;
	int status;
	char words[MESSAGE_LENGTH * 4]; /* the last thing the server gave as a reason */
	char problem[256]; /* the library's last complaint without words of the server */
} seen;

static struct {
	bool is_up, is_reconnecting, has_udp, opens_adapter;
	char *settings;
	const char *detail, *limit;
	uint64_t bytes;
	int64_t last_traffic;
} tunnel;

/* Output */

static void write_line(struct text *line)
{
	text_add(line, "\n");
	if (!line->is_broken)
		system_write(line->data, line->length);
	text_free(line);
}

static void say(struct text *line)
{
	system_lock(OUTPUT);
	if (!has_ended)
		write_line(line);
	else
		text_free(line);
	system_unlock(OUTPUT);
}

static struct text open_event(const char *name)
{
	struct text line = { 0 };
	text_add(&line, "{\"event\":\"");
	text_add(&line, name);
	text_add(&line, "\"");
	return line;
}

static void put_key(struct text *line, const char *key)
{
	text_add(line, ",\"");
	text_add(line, key);
	text_add(line, "\":");
}

static void put_text(struct text *line, const char *key, const char *value, size_t most, bool has_lines)
{
	put_key(line, key);
	text_string(line, value && *value ? value : NULL, most, has_lines);
}

static void put_bool(struct text *line, const char *key, bool value)
{
	put_key(line, key);
	text_add(line, value ? "true" : "false");
}

static void put_number(struct text *line, const char *key, long long value)
{
	put_key(line, key);
	text_number(line, value);
}

/* A count of seconds, or null for 0 and less. */
static void put_seconds(struct text *line, const char *key, long long value)
{
	if (value > 0)
		put_number(line, key, value);
	else
		put_text(line, key, NULL, 0, false);
}

static void say_log(const char *message)
{
	int64_t minute = system_now() / (60 * SECONDS);
	struct text line = { 0 };

	system_lock(OUTPUT);
	if (minute != log_minute) {
		if (log_dropped) {
			text_add(&line, "{\"log\":\"");
			text_number(&line, log_dropped);
			text_add(&line, " lines left out\"}");
			if (!has_ended)
				write_line(&line);
			else
				text_free(&line);
		}
		log_minute = minute;
		log_lines = log_dropped = 0;
	}
	if (has_ended || ++log_lines > LOG_LINES)
		log_dropped++;
	else {
		text_add(&line, "{\"log\":");
		text_string(&line, message, LOG_LENGTH, false);
		text_add(&line, "}");
		write_line(&line);
	}
	system_unlock(OUTPUT);
}

/* The last line, and the end of the program. Only the first thread that comes here gets through. */
static _Noreturn void finish(struct text *line, int code)
{
	text_add(line, "}");
	system_lock(STATE);
	/* If nobody reads any more, the clock ends the program. */
	if (!state.exit_at)
		state.exit_at = system_now() + LAST_WORD_TIME;
	system_unlock(STATE);
	system_lock(OUTPUT);
	if (has_ended) {
		system_unlock(OUTPUT);
		for (;;)
			system_sleep(1000);
	}
	has_ended = true;
	if (line->is_broken) {
		text_free(line);
		*line = open_event("ended");
		text_add(line, ",\"why\":\"internal\",\"field\":null,\"detail\":\"no memory for the last line\"}");
		code = INTERNAL_CODE;
	}
	write_line(line);
	secret_forget_all();
	system_exit(code);
}

static struct text open_end(const char *why)
{
	struct text line = open_event("ended");
	text_add(&line, ",\"why\":\"");
	text_add(&line, why);
	text_add(&line, "\"");
	return line;
}

/* What every end of its kind has. */
static void put_account(struct text *line)
{
	if (input.mode == SIGN_IN) {
		put_bool(line, "password_sent", sign_in.password_sent);
		put_bool(line, "code_sent", sign_in.code_sent);
	} else
		put_bool(line, "logged_out", seen.has_said_goodbye);
}

static _Noreturn void end(const char *why, const char *detail)
{
	struct text line = open_end(why);
	put_account(&line);
	if (detail)
		put_text(&line, "detail", detail, NAME_LENGTH, false);
	finish(&line, strcmp(why, "requested") ? ENDED_CODE : REQUESTED_CODE);
}

static _Noreturn void fail(const char *detail)
{
	struct text line = open_end("internal");
	put_account(&line);
	put_text(&line, "field", NULL, 0, false);
	put_text(&line, "detail", detail, NAME_LENGTH, false);
	finish(&line, INTERNAL_CODE);
}

static _Noreturn void refuse_input(const char *field, const char *detail)
{
	struct text line = open_end("bad_input");
	put_account(&line);
	put_text(&line, "field", field, NAME_LENGTH, false);
	put_text(&line, "detail", detail, NAME_LENGTH, false);
	finish(&line, BAD_INPUT_CODE);
}

/* Stopping */

/* With every field that this reason has. */
static _Noreturn void end_tunnel_line(const char *why)
{
	struct text line = open_end(why);
	put_account(&line);
	if (!strcmp(why, "server_ended") || !strcmp(why, "server_refused"))
		put_text(&line, "message", seen.words, NAME_LENGTH, false);
	if (!strcmp(why, "server_ended"))
		put_text(&line, "limit", tunnel.limit, NAME_LENGTH, false);
	if (!strcmp(why, "no_adapter") || !strcmp(why, "bad_settings"))
		put_text(&line, "detail", tunnel.detail, NAME_LENGTH, false);
	if (!strcmp(why, "no_connection"))
		put_text(&line, "detail", seen.problem, NAME_LENGTH, false);
	finish(&line, strcmp(why, "requested") ? ENDED_CODE : REQUESTED_CODE);
}

static void end_late(void)
{
	const char *why;
	system_lock(STATE);
	why = state.stop_reason;
	system_unlock(STATE);
	end_tunnel_line(why);
}

/* From any thread. The first reason stays. */
static void stop(const char *why)
{
	if (input.mode == SIGN_IN)
		end(why, NULL);
	system_lock(STATE);
	if (!state.stop_reason) {
		state.stop_reason = why;
		state.goodbye_until = system_now() + GOODBYE_TIME;
		system_command(commands, OC_CMD_CANCEL);
	}
	system_unlock(STATE);
}

static bool is_stopping(void)
{
	bool result;
	system_lock(STATE);
	result = state.stop_reason != NULL;
	system_unlock(STATE);
	return result;
}

static void set_deadline(int64_t milliseconds, const char *reason)
{
	system_lock(STATE);
	state.deadline = milliseconds ? system_now() + milliseconds : 0;
	state.deadline_reason = reason;
	system_unlock(STATE);
}

static void watch_clock(void)
{
	int64_t next_count = 0;
	for (;;) {
		const char *late = NULL;
		bool is_goodbye_over = false;
		int64_t now = system_now();

		system_lock(STATE);
		if (state.exit_at && now >= state.exit_at)
			system_exit(ENDED_CODE);
		if (state.goodbye_until && now >= state.goodbye_until) {
			state.goodbye_until = 0;
			state.exit_at = now + LAST_WORD_TIME;
			is_goodbye_over = true;
		}
		if (state.deadline && now >= state.deadline && !state.stop_reason) {
			state.deadline = 0;
			late = state.deadline_reason;
		}
		if (state.counts_traffic && !state.stop_reason && now >= next_count) {
			next_count = now + 5 * SECONDS;
			system_command(commands, OC_CMD_STATS);
		}
		system_unlock(STATE);
		/* In a thread of its own: it can wait for an output that nobody reads. */
		if (is_goodbye_over && !system_run(end_late))
			system_exit(ENDED_CODE);
		if (late && !strcmp(late, "input"))
			refuse_input(NULL, "the input was not complete in time");
		if (late)
			stop(late);
		system_sleep(50);
	}
}

/* Input */

static void take_line(const char *line, size_t length)
{
	const char *bad;
	char *code = NULL;
	bool is_complete, is_wanted;

	system_lock(STATE);
	is_complete = state.is_input_complete;
	is_wanted = state.wants_code;
	system_unlock(STATE);
	if (!is_complete) {
		switch (input_line(&input, line, length, &bad)) {
		case INPUT_BAD:
			refuse_input(bad, "a line is unknown, missing, repeated or not as it has to be");
		case INPUT_COMPLETE:
			system_lock(STATE);
			state.is_input_complete = true;
			state.deadline = 0;
			system_change();
			system_unlock(STATE);
		case INPUT_MORE:
			return;
		}
	}
	/* A tunnel has no questions. */
	if (input.mode == TUNNEL)
		return;
	if (is_wanted && length > 5 && length <= 5 + ANSWER_MOST && !memcmp(line, "code=", 5))
		code = copy_plain_utf8(line + 5, length - 5);
	if (!code)
		refuse_input("code", is_wanted ? "not an answer" : "nobody has asked for it");
	system_lock(STATE);
	state.code = code;
	state.wants_code = false;
	system_change();
	system_unlock(STATE);
}

static void read_input(void)
{
	static char line[LINE_MOST + 1];
	char block[1024];
	size_t length = 0;
	int i, count;

	while ((count = system_read(block, sizeof(block))) > 0) {
		for (i = 0; i < count; i++) {
			if (block[i] != '\n') {
				if (length == sizeof(line))
					refuse_input(NULL, "a line is too long");
				line[length++] = block[i];
				continue;
			}
			take_line(line, length);
			wipe(line, length);
			length = 0;
		}
		wipe(block, sizeof(block));
	}
	stop("requested");
}

/* What the library says. Its own words are in `format`, those of the server are not, so it is `format` that decides. */

static const char *after(const char *text, const char *start)
{
	return strncmp(text, start, strlen(start)) ? NULL : text + strlen(start);
}

static void keep_words(const char *words)
{
	size_t length;
	snprintf(seen.words, sizeof(seen.words), "%s", words ? words : "");
	length = strlen(seen.words);
	while (length && (seen.words[length - 1] == '\n' || seen.words[length - 1] == '\r'))
		seen.words[--length] = 0;
}

static void set_udp(bool has_udp)
{
	struct text line;
	if (!tunnel.is_up || tunnel.has_udp == has_udp)
		return;
	tunnel.has_udp = has_udp;
	line = open_event("transport");
	put_bool(&line, "udp", has_udp);
	text_add(&line, "}");
	say(&line);
}

static void notice(int level, const char *format, const char *text)
{
	const char *rest;

	if (after(format, "Connected to HTTPS on "))
		seen.is_encrypted = true;
	else if (after(format, "XML POST enabled"))
		seen.is_first_request_over = true;
	else if (after(format, "%s https://")) {
		/* What is fetched between the first answer and its form is the program for a host scan. It is not even loaded. */
		if (input.mode == SIGN_IN && seen.is_first_request_over && after(text, "GET "))
			end("host_scan", NULL);
		seen.is_first_request_over = false;
	}
	else if (strstr(format, "Cisco Secure Desktop") || strstr(format, "CSD hostscan"))
		end("host_scan", NULL);
	else if (after(format, "Server requested SSL client certificate"))
		seen.wants_certificate = true;
	else if (after(format, "SSL connection failure due to fatal alert") && strstr(text, "ertificate"))
		seen.wants_certificate = true;
	else if (after(format, "Got HTTP response: ") && (rest = after(text, "Got HTTP response: ")) && strlen(rest) >= 12) {
		seen.status = atoi(rest + 9);
		keep_words(seen.status >= 400 && strlen(rest) > 13 ? rest + 13 : "");
	} else if (after(format, "Got inappropriate HTTP CONNECT response: ")) {
		seen.is_refused = true;
		keep_words(after(text, "Got inappropriate HTTP CONNECT response: "));
	} else if (after(format, "VPN service unavailable; reason: ")) {
		seen.is_refused = true;
		rest = after(text, "VPN service unavailable; reason: ");
		/* The library's own word when the server gave no reason. */
		keep_words(rest && !after(rest, "<unknown>") ? rest : "");
	} else if (after(format, "Received server disconnect")) {
		/* Received server disconnect: b0 'words' */
		seen.server_ended = true;
		rest = strchr(text, '\'');
		keep_words(rest ? rest + 1 : "");
		if (rest && strrchr(seen.words, '\''))
			*strrchr(seen.words, '\'') = 0;
	} else if (after(format, "received server terminate packet")) {
		seen.server_ended = true;
		keep_words("");
	} else if (after(format, "No IP address received"))
		tunnel.detail = "no address";
	else if (after(format, "Reconnect gave different"))
		seen.has_other_settings = true;
	else if (after(format, "Send BYE packet"))
		seen.has_said_goodbye = true;
	else if (after(format, "Short write writing BYE packet") || after(format, "Write error on "))
		seen.has_said_goodbye = false;
	else if (after(format, "Established DTLS connection"))
		set_udp(true);
	else if (after(format, "DTLS Dead Peer Detection") || after(format, "DTLS Rehandshake failed") || after(format, "DTLS handshake failed"))
		set_udp(false);
	else if (!strcmp(format, "%s\n"))
		/* The message or the error of a form without fields. */
		keep_words(text);

	/* Without %s there is nothing of the server in it, and before there is a connection, or while the adapter is opened, there cannot be. */
	if (level == PRG_ERR && (!strstr(format, "%s") || !seen.is_encrypted || tunnel.opens_adapter))
		snprintf(seen.problem, sizeof(seen.problem), "%.*s", (int)strcspn(text, "\r\n"), text);
}

static void __attribute__((format(printf, 3, 4))) progress(void *data, int level, const char *format, ...)
{
	va_list arguments;
	int length;
	size_t size;
	char *text;

	(void)data;
	va_start(arguments, format);
	length = vsnprintf(NULL, 0, format, arguments);
	va_end(arguments);
	size = (size_t)length + 1;
	text = length >= 0 ? malloc(size) : NULL;
	if (!text)
		return;
	va_start(arguments, format);
	vsnprintf(text, size, format, arguments);
	va_end(arguments);
	notice(level, format, text);
	/* Of several lines in one, all but the last break stay as blanks. */
	while (length && (text[length - 1] == '\n' || text[length - 1] == '\r'))
		text[--length] = 0;
	/* That the library does not trust the server is only the start of check_certificate(). */
	if (length && level <= PRG_INFO && !after(format, "Server certificate verify failed"))
		say_log(text);
	wipe(text, size);
	free(text);
}

/* The server's key */

static _Noreturn void refuse_certificate(const char *problem, const struct judgement *judgement, const char *pin)
{
	struct text line = open_end("certificate");
	char error[16] = "";

	if (judgement->error)
		snprintf(error, sizeof(error), "0x%08lx", judgement->error);
	put_account(&line);
	put_text(&line, "problem", problem, NAME_LENGTH, false);
	put_text(&line, "pin", pin, NAME_LENGTH, false);
	put_text(&line, "subject", judgement->subject, NAME_LENGTH, false);
	put_text(&line, "issuer", judgement->issuer, NAME_LENGTH, false);
	put_text(&line, "error", error, NAME_LENGTH, false);
	finish(&line, ENDED_CODE);
}

/* For every connection over TLS, because the library is told to trust nobody by itself. */
static int check_certificate(void *data, const char *reason)
{
	static const char *const problems[] = { "", "unknown_issuer", "wrong_name", "expired", "revoked", "other" };
	const char *pin = openconnect_get_peer_cert_hash(vpn);
	struct judgement judgement;

	(void)data;
	(void)reason;
	if (!pin)
		fail("the server has no key");
	if (input.values[IN_PIN]) {
		/* Compared here, because the library also accepts the start of a pin. */
		if (!strcmp(pin, input.values[IN_PIN]))
			return 0;
		system_judge(vpn, NULL, &judgement);
		/* The library connects twice if the first answer breaks off. The first server may have the cookie, which "certificate" denies. */
		if (input.mode == TUNNEL && seen.is_encrypted && !tunnel.is_up)
			end_tunnel_line("server_refused");
		refuse_certificate("changed", &judgement, pin);
	}
	system_judge(vpn, input.values[IN_HOST], &judgement);
	if (judgement.trust == TRUSTED)
		return 0;
	refuse_certificate(problems[judgement.trust], &judgement, pin);
}

/* The library asks before every new server, so this is also where it is kept from going to another one. */
static int look_up(void *data, const char *node, const char *service, const struct addrinfo *hints, struct addrinfo **result)
{
	struct addrinfo numeric = *hints;
	int error;

	(void)data;
	if (strcasecmp(node, input.values[IN_HOST]) || strcmp(service, input.values[IN_PORT])) {
		struct text line = open_end("redirected");
		put_account(&line);
		put_text(&line, "host", node, NAME_LENGTH, false);
		put_number(&line, "port", atoi(service));
		finish(&line, ENDED_CODE);
	}
	if (input.mode == TUNNEL) {
		numeric.ai_flags |= AI_NUMERICHOST;
		return getaddrinfo(input.values[IN_ADDRESS], service, &numeric, result);
	}
	error = getaddrinfo(node, service, hints, result);
	if (error)
		end("host_not_found", NULL);
	return 0;
}

/* Forms */

static void say_message(const char *kind, const char *text)
{
	struct text line;
	if (!text || !*text || ++sign_in.messages > MESSAGES_MOST)
		return;
	line = open_event("message");
	put_text(&line, "kind", kind, NAME_LENGTH, false);
	put_text(&line, "text", text, MESSAGE_LENGTH, true);
	text_add(&line, "}");
	say(&line);
}

static _Noreturn void end_refused(const char *words)
{
	struct text line = open_end("refused");
	put_account(&line);
	put_text(&line, "what", sign_in.last_sent, NAME_LENGTH, false);
	put_text(&line, "message", words, MESSAGE_LENGTH, true);
	finish(&line, ENDED_CODE);
}

static _Noreturn void end_unanswered(const char *field)
{
	struct text line = open_end("more_answers_needed");
	put_account(&line);
	put_text(&line, "field", field, NAME_LENGTH, false);
	finish(&line, ENDED_CODE);
}

static _Noreturn void end_without_group(const char *why, const struct oc_form_opt_select *list)
{
	struct text line = open_end(why);
	int i;
	put_account(&line);
	put_key(&line, "groups");
	text_add(&line, "[");
	for (i = 0; i < list->nr_choices && i < GROUPS_MOST; i++) {
		const struct oc_choice *choice = list->choices[i];
		text_add(&line, i ? "," : "");
		text_string(&line, choice->label && *choice->label ? choice->label : choice->name, NAME_LENGTH, false);
	}
	text_add(&line, "]");
	finish(&line, ENDED_CODE);
}

static const char *choose_group(const struct oc_form_opt_select *list)
{
	const char *group = input.values[IN_GROUP], *start = NULL;
	size_t length = group ? strlen(group) : 0;
	int i, starts = 0;

	if (!group && list->nr_choices == 1)
		return list->choices[0]->name;
	if (!group)
		end_without_group("group_needed", list);
	for (i = 0; i < list->nr_choices; i++) {
		const struct oc_choice *choice = list->choices[i];
		if (!strcmp(choice->name, group) || (choice->label && !strcasecmp(choice->label, group)))
			return choice->name;
		if (choice->label && !strncasecmp(choice->label, group, length)) {
			start = choice->name;
			starts++;
		}
	}
	if (starts != 1)
		end_without_group("group_unknown", list);
	return start;
}

static bool starts_like(const char *text, const char *start)
{
	return !strncasecmp(text, start, strlen(start));
}

static bool is_username(const struct oc_form_opt *field)
{
	return field->type == OC_FORM_OPT_TEXT && (starts_like(field->name, "user") || starts_like(field->name, "uname"));
}

static bool contains(const char *text, const char *words)
{
	for (; *text; text++)
		if (starts_like(text, words))
			return true;
	return false;
}

static bool says_no(const char *message)
{
	static const char *const words[] = { "login failed", "login denied", "login error", "logon failed", "authentication failed", "access denied",
		"incorrect", "invalid", "rejected", "not valid", "try again" };
	size_t i;
	for (i = 0; message && i < sizeof(words) / sizeof(*words); i++)
		if (contains(message, words[i]))
			return true;
	return false;
}

static bool is_same(const char *one, const char *other)
{
	return !strcmp(one ? one : "", other ? other : "");
}

/* A server has no other way to say that a password was wrong than to ask again. */
static bool is_refusal(const struct oc_auth_form *form)
{
	const struct oc_form_opt *field;
	if (!sign_in.password_sent && !sign_in.code_sent)
		return false;
	if ((form->error && *form->error) || says_no(form->message))
		return true;
	for (field = form->opts; field; field = field->next) {
		if (field->flags & OC_FORM_OPT_IGNORE)
			continue;
		if (is_username(field) && !field->_value)
			return true;
		if (field->type == OC_FORM_OPT_PASSWORD)
			return is_same(field->name, sign_in.last_field) && is_same(form->message, sign_in.last_message) && !is_same(form->auth_id, "challenge");
	}
	return false;
}

static char *ask_for_code(const char *message)
{
	struct text line = open_event("question");
	int64_t left;
	char *code;

	put_text(&line, "what", "code", NAME_LENGTH, false);
	put_text(&line, "message", message, MESSAGE_LENGTH, true);
	put_number(&line, "seconds", ANSWER_TIME / SECONDS);
	text_add(&line, "}");
	system_lock(STATE);
	left = state.deadline - system_now();
	state.deadline = system_now() + ANSWER_TIME;
	state.wants_code = true;
	system_unlock(STATE);
	say(&line);
	system_lock(STATE);
	while (state.wants_code)
		system_wait_for_change();
	code = state.code;
	state.code = NULL;
	state.deadline = system_now() + (left > 0 ? left : 1);
	system_unlock(STATE);
	if (!code)
		fail("no memory");
	secret_add(code);
	return code;
}

static void answer(struct oc_form_opt *field, const char *value)
{
	if (openconnect_set_option_value(field, value))
		fail("no memory");
}

static char *copy(const char *text)
{
	char *result = strdup(text ? text : "");
	if (!result)
		fail("no memory");
	return result;
}

/* The password goes once to the first field for one, the code to every other. */
static void answer_password(const struct oc_auth_form *form, struct oc_form_opt *field)
{
	static const char *const others[] = { "new_password", "verify_password", "verify_pin", "whichpin" };
	size_t i;
	bool is_second = field->flags & SECOND_AUTH || !strcmp(field->name, "secondary_password") || !strcmp(field->name, "answer") || is_same(form->auth_id, "challenge");

	for (i = 0; i < sizeof(others) / sizeof(*others); i++)
		if (!strcmp(field->name, others[i]))
			end_unanswered(field->label);
	if (is_second || sign_in.password_sent) {
		char *code = ask_for_code(form->message);
		answer(field, code);
		wipe(code, strlen(code));
		free(code);
		sign_in.code_sent = true;
		sign_in.last_sent = "code";
		return;
	}
	answer(field, input.values[IN_PASSWORD]);
	sign_in.password_sent = true;
	sign_in.last_sent = "password";
	sign_in.last_field = copy(field->name);
	sign_in.last_message = copy(form->message);
}

static int answer_form(void *data, struct oc_auth_form *form)
{
	struct oc_form_opt *field;
	bool is_empty = true;

	(void)data;
	seen.is_first_request_over = false;
	if (++sign_in.forms > FORMS_MOST)
		end("unexpected_answer", "too many forms");
	for (field = form->opts; field; field = field->next) {
		/* Before the library acts on it: it would open a browser. */
		if (field->type == OC_FORM_OPT_SSO_TOKEN || field->type == OC_FORM_OPT_SSO_USER)
			end("single_sign_on", NULL);
		if (!field->name)
			end("unexpected_answer", "a field without a name");
	}
	if (is_refusal(form))
		end_refused(form->error && *form->error ? form->error : form->message);
	say_message("banner", form->banner);
	say_message("error", form->error);

	if (form->authgroup_opt) {
		answer(&form->authgroup_opt->form, choose_group(form->authgroup_opt));
		/* The other fields depend on the group, so the server is asked for the form again. */
		if (!sign_in.has_group) {
			sign_in.has_group = true;
			return OC_FORM_RESULT_NEWGROUP;
		}
	}
	/* Not what a question will say anyway. */
	if (!sign_in.password_sent)
		say_message("notice", form->message);

	for (field = form->opts; field; field = field->next) {
		if (field->flags & OC_FORM_OPT_IGNORE || field == (struct oc_form_opt *)form->authgroup_opt)
			continue;
		switch (field->type) {
		case OC_FORM_OPT_SELECT: {
			struct oc_form_opt_select *list = (struct oc_form_opt_select *)field;
			if (list->nr_choices != 1)
				end_unanswered(field->label ? field->label : field->name);
			answer(field, list->choices[0]->name);
			is_empty = false;
			break;
		}
		case OC_FORM_OPT_TEXT:
			if (field->_value)
				;
			else if (is_username(field) && input.values[IN_USERNAME])
				answer(field, input.values[IN_USERNAME]);
			else if (!strcmp(field->name, "answer"))
				answer_password(form, field);
			else
				end_unanswered(field->label);
			is_empty = false;
			break;
		case OC_FORM_OPT_PASSWORD:
			answer_password(form, field);
			is_empty = false;
			break;
		}
	}
	if (!is_empty)
		sign_in.empty_forms = 0;
	else if (++sign_in.empty_forms >= EMPTY_FORMS_MOST)
		end("unexpected_answer", "forms without a question");
	return OC_FORM_RESULT_OK;
}

/* Sign-in */

static void put_server(char *url, size_t size)
{
	const char *host = input.values[IN_HOST];
	bool is_ipv6 = strchr(host, ':') != NULL;
	snprintf(url, size, "https://%s%s%s:%s/%s", is_ipv6 ? "[" : "", host, is_ipv6 ? "]" : "", input.values[IN_PORT], input.values[IN_USER_GROUP] ? input.values[IN_USER_GROUP] : "");
}

static _Noreturn void run_sign_in(void)
{
	char address[64] = "";
	const char *cookie, *peer;
	struct text line;
	int result;

	secret_add(input.values[IN_PASSWORD]);
	set_deadline(SIGN_IN_TIME, "timeout");
	result = openconnect_obtain_cookie(vpn);
	if (result) {
		bool has_sent = sign_in.password_sent || sign_in.code_sent;
		/* What the server said last, if it gave a reason: words of its own, or HTTP's. */
		if (!has_sent && (seen.wants_certificate || (seen.status == 401 && contains(seen.words, "certificate"))))
			end("client_certificate", NULL);
		/* The library does not say what it was told in this one case, "Certificate Validation Failure" (handle_auth_form in auth.c). */
		if (!has_sent && result == -EPERM && !seen.words[0] && seen.status == 200)
			end("client_certificate", NULL);
		if (has_sent && seen.is_encrypted && (result == -EPERM || seen.status == 401 || seen.status == 403))
			end_refused(seen.words);
		if (!has_sent && result == -EPERM && seen.words[0])
			end_refused(seen.words);
		if (!seen.status)
			end("no_connection", seen.problem);
		end("unexpected_answer", seen.problem);
	}
	cookie = openconnect_get_cookie(vpn);
	if (!cookie || !is_cookie(cookie))
		end("unexpected_answer", "no usable session");
	secret_add(cookie);
	/* The library gives the address it was connected to, IPv6 in brackets. */
	peer = openconnect_get_hostname(vpn);
	snprintf(address, sizeof(address), "%s", peer[0] == '[' ? peer + 1 : peer);
	address[strcspn(address, "]")] = 0;
	if (!is_address(address) || !openconnect_get_peer_cert_hash(vpn))
		fail("no address or no key of the server");

	line = open_event("signed_in");
	put_text(&line, "host", input.values[IN_HOST], NAME_LENGTH, false);
	put_number(&line, "port", atoi(input.values[IN_PORT]));
	put_text(&line, "address", address, NAME_LENGTH, false);
	put_text(&line, "pin", openconnect_get_peer_cert_hash(vpn), NAME_LENGTH, false);
	/* It has nothing that JSON would escape. */
	text_add(&line, ",\"cookie\":\"");
	text_add(&line, cookie);
	text_add(&line, "\"");
	/* The connection is not closed politely, which would be a word too many about a session that has just begun. */
	finish(&line, REQUESTED_CODE);
}

/* Tunnel */

static int usable_mtu(int mtu)
{
	return mtu > 9000 ? 9000 : mtu;
}

static int udp_port(const struct oc_vpn_option *options)
{
	const char *port = settings_option(options, "X-DTLS-Port");
	int number;
	if (!port)
		port = settings_option(options, "X-DTLS12-Port");
	number = port ? atoi(port) : 0;
	return number > 0 && number < 65536 && !is_same(input.values[IN_UDP], "no") ? number : 0;
}

/* The settings as text, or null with the reason in tunnel.detail. */
static char *describe(int *mtu)
{
	const struct oc_ip_info *info;
	const struct oc_vpn_option *options, *udp_options;
	struct text text = { 0 };
	char *result = NULL;

	openconnect_get_ip_info(vpn, &info, &options, &udp_options);
	*mtu = usable_mtu(info->mtu);
	tunnel.detail = *mtu < 576 ? "an MTU that is too small" : settings_describe(&text, info, options);
	if (!tunnel.detail) {
		put_seconds(&text, "udp_port", udp_port(udp_options));
		if (text.is_broken || text.length > SETTINGS_MOST)
			tunnel.detail = "too much of everything";
		else
			result = copy(text.data);
	}
	text_free(&text);
	return result;
}

/* The library tries again when it gets no adapter, and without a name it takes any. No adapter can have this name, so that it says goodbye. */
static void refuse_adapter(void)
{
	openconnect_setup_tun_device(vpn, NULL, "?/");
}

static void set_up(void *data)
{
	const struct oc_vpn_option *options;
	struct text line;
	char *banner;
	bool has_failed;
	int mtu;

	(void)data;
	if (is_stopping()) {
		refuse_adapter();
		return;
	}
	tunnel.settings = describe(&mtu);
	if (!tunnel.settings) {
		stop("bad_settings");
		refuse_adapter();
		return;
	}
	seen.problem[0] = 0;
	tunnel.opens_adapter = true;
	has_failed = openconnect_setup_tun_device(vpn, NULL, input.values[IN_ADAPTER]) != 0;
	tunnel.opens_adapter = false;
	if (has_failed) {
		static char problem[sizeof(seen.problem)];
		memcpy(problem, seen.problem, sizeof(problem));
		/* The library says it only when it found the adapter. */
		tunnel.detail = problem[0] ? problem : "no TAP adapter with this name";
		stop("no_adapter");
		refuse_adapter();
		return;
	}
	openconnect_get_ip_info(vpn, NULL, &options, NULL);
	banner = settings_banner(options);
	tunnel.has_udp = openconnect_get_dtls_cipher(vpn) != NULL;
	line = open_event("up");
	text_add(&line, ",");
	text_add(&line, tunnel.settings);
	put_number(&line, "mtu", mtu);
	put_text(&line, "banner", banner, MESSAGE_LENGTH, true);
	put_bool(&line, "udp", tunnel.has_udp);
	put_text(&line, "tls", openconnect_get_cstp_cipher(vpn), NAME_LENGTH, false);
	put_text(&line, "dtls", openconnect_get_dtls_cipher(vpn), NAME_LENGTH, false);
	put_seconds(&line, "expires", openconnect_get_auth_expiration(vpn) ? (long long)openconnect_get_auth_expiration(vpn) - (long long)time(NULL) : 0);
	put_seconds(&line, "idle", openconnect_get_idle_timeout(vpn));
	text_add(&line, "}");
	free(banner);
	if (line.is_broken)
		fail("no memory");
	set_deadline(0, NULL);
	tunnel.is_up = true;
	tunnel.last_traffic = system_now();
	system_lock(STATE);
	state.counts_traffic = openconnect_get_idle_timeout(vpn) > 0;
	system_unlock(STATE);
	say(&line);
}

/* Called for every new socket. One for TCP while the tunnel is up means that the connection broke. */
static void begin_socket(void *data, int socket)
{
	struct text line;
	(void)data;
	if (!tunnel.is_up || tunnel.is_reconnecting || !system_is_tcp(socket))
		return;
	tunnel.is_reconnecting = true;
	set_deadline(RECONNECT_TIME, "connection_lost");
	line = open_event("reconnecting");
	text_add(&line, "}");
	say(&line);
}

static void reconnected(void *data)
{
	struct text line;
	int mtu;
	char *settings = describe(&mtu);

	(void)data;
	if (!settings || !tunnel.settings || strcmp(settings, tunnel.settings)) {
		free(settings);
		stop("settings_changed");
		return;
	}
	free(settings);
	tunnel.is_reconnecting = false;
	set_deadline(0, NULL);
	line = open_event("reconnected");
	put_number(&line, "mtu", mtu);
	text_add(&line, "}");
	say(&line);
}

static void count_traffic(void *data, const struct oc_stats *stats)
{
	(void)data;
	if (stats->tx_bytes + stats->rx_bytes != tunnel.bytes) {
		tunnel.bytes = stats->tx_bytes + stats->rx_bytes;
		tunnel.last_traffic = system_now();
	}
}

/* Which of the limits it has named the server has probably used. */
static const char *reached_limit(void)
{
	time_t expires = openconnect_get_auth_expiration(vpn);
	int idle = openconnect_get_idle_timeout(vpn);
	if (expires && time(NULL) + 5 >= expires)
		return "session";
	/* The traffic is looked at every five seconds. */
	return idle > 0 && system_now() - tunnel.last_traffic + 10 * SECONDS >= (int64_t)idle * SECONDS ? "idle" : NULL;
}

static _Noreturn void end_tunnel(int result, bool had_session)
{
	const char *why;

	tunnel.limit = seen.server_ended && tunnel.is_up ? reached_limit() : NULL;
	system_lock(STATE);
	if (!state.stop_reason) {
		state.stop_reason = seen.server_ended ? "server_ended"
			: seen.has_other_settings ? "settings_changed"
			: result == -EPERM ? "session_refused"
			: had_session ? "connection_lost"
			: tunnel.detail ? "bad_settings"
			: seen.is_refused || seen.is_encrypted ? "server_refused" : "no_connection";
		state.goodbye_until = system_now() + GOODBYE_TIME;
	}
	why = state.stop_reason;
	system_unlock(STATE);
	/* Before the last line, so that the server has heard it when the starter goes on. */
	openconnect_vpninfo_free(vpn);
	end_tunnel_line(why);
}

static _Noreturn void run_tunnel(void)
{
	static char cookie[4096 + 16];
	bool has_udp = !is_same(input.values[IN_UDP], "no");
	int result;

	secret_add(input.values[IN_COOKIE]);
	set_deadline(CONNECT_TIME, "timeout");
	/* With its name: the library takes a value with a = in it for a cookie of another name. */
	snprintf(cookie, sizeof(cookie), "webvpn=%s", input.values[IN_COOKIE]);
	if (openconnect_set_cookie(vpn, cookie))
		fail("no memory");
	wipe(cookie, sizeof(cookie));
	openconnect_set_dpd(vpn, QUESTIONS_EVERY);
	openconnect_set_protect_socket_handler(vpn, begin_socket);
	openconnect_set_setup_tun_handler(vpn, set_up);
	openconnect_set_reconnected_handler(vpn, reconnected);
	openconnect_set_stats_handler(vpn, count_traffic);
	if (!has_udp)
		openconnect_disable_dtls(vpn);
	result = openconnect_make_cstp_connection(vpn);
	if (result)
		end_tunnel(result, false);
	if (has_udp && openconnect_setup_dtls(vpn, 60))
		openconnect_disable_dtls(vpn);
	result = openconnect_mainloop(vpn, RECONNECT_TIME / SECONDS, RECONNECT_INTERVAL_MIN);
	end_tunnel(result, true);
}

int main(int count, char **arguments)
{
	const char *problem = system_start(), *version;
	char url[600];
	struct text line = open_event("started");

	input.mode = count == 2 && !strcmp(arguments[1], "tunnel") ? TUNNEL : SIGN_IN;
	version = openconnect_get_version();
	put_number(&line, "contract", CONTRACT);
	put_text(&line, "program", PROGRAM, NAME_LENGTH, false);
	put_text(&line, "library", version, NAME_LENGTH, false);
	text_add(&line, "}");
	say(&line);
	if (count != 2 || (strcmp(arguments[1], "tunnel") && strcmp(arguments[1], "signin")))
		refuse_input(NULL, "the command line is signin or tunnel");
	if (problem)
		fail(problem);

	/* What main.c of openconnect says it is, because servers go by it. */
	vpn = openconnect_vpninfo_new("AnyConnect-compatible OpenConnect VPN Agent", check_certificate, NULL, answer_form, progress, NULL);
	if (!vpn || openconnect_init_ssl() || openconnect_set_protocol(vpn, "anyconnect"))
		fail("the library does not start");
	commands = openconnect_setup_cmd_pipe(vpn);
	set_deadline(INPUT_TIME, "input");
	if (!system_run(watch_clock) || !system_run(read_input))
		fail("no threads");
	system_lock(STATE);
	while (!state.is_input_complete)
		system_wait_for_change();
	system_unlock(STATE);

	/* More than goes to the log, for notice(). */
	openconnect_set_loglevel(vpn, PRG_DEBUG);
	openconnect_set_system_trust(vpn, 0);
	openconnect_disable_ipv6(vpn);
	/* None of HTTP's own sign-ins: with one of them Windows would give any server a proof of the user's Windows password. */
	openconnect_set_http_auth(vpn, "");
	openconnect_override_getaddrinfo(vpn, look_up);
	put_server(url, sizeof(url));
	if (openconnect_parse_url(vpn, url))
		fail("the address of the server was not understood");
	if (input.mode == TUNNEL)
		run_tunnel();
	run_sign_in();
}
