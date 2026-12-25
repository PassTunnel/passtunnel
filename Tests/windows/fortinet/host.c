/* A small program around libopenconnect, for the trial. It does what openconnect.exe cannot do on Windows without a script and a console:
 * say what the server wants in a form a program can check, and stop when it is told to.
 *
 *   host.exe signin URL [PIN]                               as the user. Standard input: user name, password, and a code if one is asked for
 *   host.exe tunnel HOST PORT ADDRESS PIN ADAPTER [no-dtls]  with few rights. Standard input: the cookie, then nothing until the end
 *
 * Each event and each of openconnect's own messages is one line of JSON on standard output. The end of standard input ends the tunnel and the
 * session at the server.
 */
#define _GNU_SOURCE
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <wincrypt.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "openconnect.h"

static struct openconnect_info *vpn;
static const char *pin, *address, *adapter;
static char *name;
static int forms, code_was_asked, has_reported, has_no_adapter;
static char *last_report;

static char *utf8(const wchar_t *text)
{
	int size = WideCharToMultiByte(CP_UTF8, 0, text, -1, NULL, 0, NULL, NULL);
	char *result = malloc(size);
	WideCharToMultiByte(CP_UTF8, 0, text, -1, result, size, NULL, NULL);
	return result;
}

/* Text of the server, so everything that could end a string or a line is escaped. */
static void append(char *out, size_t size, const char *format, ...)
{
	size_t used = strlen(out);
	va_list args;
	va_start(args, format);
	vsnprintf(out + used, size - used, format, args);
	va_end(args);
}

static void append_text(char *out, size_t size, const char *text)
{
	if (!text) {
		append(out, size, "null");
		return;
	}
	append(out, size, "\"");
	for (; *text; text++) {
		unsigned char c = *text;
		if (c < 0x20 || c == '"' || c == '\\' || c == 0x7f)
			append(out, size, "\\u%04x", c);
		else
			append(out, size, "%c", c);
	}
	append(out, size, "\"");
}

static void say(const char *line)
{
	fputs(line, stdout);
	fputc('\n', stdout);
	fflush(stdout);
}

static void event(const char *what, const char *key, const char *value)
{
	char line[4096] = "";
	append(line, sizeof(line), "{\"event\":\"%s\"", what);
	if (key) {
		append(line, sizeof(line), ",\"%s\":", key);
		append_text(line, sizeof(line), value);
	}
	append(line, sizeof(line), "}");
	say(line);
}

static char *read_line(void)
{
	static char line[8192];
	if (!fgets(line, sizeof(line), stdin))
		return NULL;
	line[strcspn(line, "\r\n")] = 0;
	return strdup(line);
}

/* Also a line of JSON, so that no text of the server can look like an event. */
static void __attribute__((format(printf, 3, 4))) progress(void *data, int level, const char *format, ...)
{
	char text[2048], line[sizeof(text) * 6 + 32] = "";
	va_list args;
	(void)data;
	(void)level;
	va_start(args, format);
	vsnprintf(text, sizeof(text), format, args);
	va_end(args);
	text[strcspn(text, "\r\n")] = 0;
	append(line, sizeof(line), "{\"log\":");
	append_text(line, sizeof(line), text);
	append(line, sizeof(line), "}");
	say(line);
}

/* What Windows says about the certificate: its own roots, its own rules, the name in the address. */
static DWORD ask_windows(void)
{
	struct oc_cert *chain = NULL;
	unsigned char *der = NULL;
	PCCERT_CONTEXT leaf;
	PCCERT_CHAIN_CONTEXT built = NULL;
	DWORD error = CERT_E_UNTRUSTEDROOT;
	int i, count, size = openconnect_get_peer_cert_DER(vpn, &der);
	HCERTSTORE store = CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, NULL);

	if (size <= 0 || !store)
		return CRYPT_E_NOT_FOUND;
	count = openconnect_get_peer_cert_chain(vpn, &chain);
	if (count > 0) {
		for (i = 0; i < count; i++)
			CertAddEncodedCertificateToStore(store, X509_ASN_ENCODING, chain[i].der_data, chain[i].der_len, CERT_STORE_ADD_USE_EXISTING, NULL);
		openconnect_free_peer_cert_chain(vpn, chain);
	}
	leaf = CertCreateCertificateContext(X509_ASN_ENCODING, der, size);
	openconnect_free_cert_info(vpn, der);
	if (leaf) {
		char usage[] = szOID_PKIX_KP_SERVER_AUTH, *usages[] = { usage };
		CERT_CHAIN_PARA want = { .cbSize = sizeof(want) };
		want.RequestedUsage.dwType = USAGE_MATCH_TYPE_OR;
		want.RequestedUsage.Usage.cUsageIdentifier = 1;
		want.RequestedUsage.Usage.rgpszUsageIdentifier = usages;
		if (CertGetCertificateChain(NULL, leaf, NULL, store, &want, 0, NULL, &built)) {
			wchar_t host[256];
			SSL_EXTRA_CERT_CHAIN_POLICY_PARA tls = { .cbSize = sizeof(tls), .dwAuthType = AUTHTYPE_SERVER, .pwszServerName = host };
			CERT_CHAIN_POLICY_PARA policy = { .cbSize = sizeof(policy), .pvExtraPolicyPara = &tls };
			CERT_CHAIN_POLICY_STATUS status = { .cbSize = sizeof(status) };
			MultiByteToWideChar(CP_UTF8, 0, openconnect_get_dnsname(vpn), -1, host, 256);
			error = CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_SSL, built, &policy, &status) ? status.dwError : GetLastError();
			CertFreeCertificateChain(built);
		} else
			error = GetLastError();
		CertFreeCertificateContext(leaf);
	}
	CertCloseStore(store, 0);
	return error;
}

/* Called for every certificate, because the library is told to trust none by itself. */
static int check_certificate(void *data, const char *reason)
{
	const char *seen = openconnect_get_peer_cert_hash(vpn);
	char error[16];
	DWORD result;
	(void)data;
	(void)reason;
	if (pin) {
		/* The library also accepts the start of a pin. */
		if (seen && !strcmp(seen, pin))
			return 0;
		event("certificate_changed", "seen", seen);
		return -1;
	}
	result = ask_windows();
	if (!result)
		return 0;
	snprintf(error, sizeof(error), "0x%08lx", result);
	event("certificate_refused", "error", error);
	event("certificate_seen", "pin", seen);
	return -1;
}

static int answer_form(void *data, struct oc_auth_form *form)
{
	struct oc_form_opt *field;
	int is_code = form->auth_id && !strcmp(form->auth_id, "_challenge");
	(void)data;
	/* The first form again means that the server refused the password, a second question for a code that it refused the code. */
	if ((!is_code && forms++) || (is_code && code_was_asked++)) {
		event("refused", "what", code_was_asked ? "code" : "password");
		return OC_FORM_RESULT_CANCELLED;
	}
	if (is_code)
		event("code_wanted", "message", form->message);
	for (field = form->opts; field; field = field->next)
		if (field->type == OC_FORM_OPT_TEXT || field->type == OC_FORM_OPT_PASSWORD) {
			char *value = read_line();
			if (!value)
				return OC_FORM_RESULT_CANCELLED;
			openconnect_set_option_value(field, value);
			SecureZeroMemory(value, strlen(value));
			free(value);
		}
	return OC_FORM_RESULT_OK;
}

static int look_up(void *data, const char *node, const char *service, const struct addrinfo *hints, struct addrinfo **result)
{
	(void)data;
	return getaddrinfo(name && !strcmp(node, name) ? address : node, service, hints, result);
}

static void append_routes(char *line, size_t size, const char *key, const struct oc_split_include *route)
{
	int first = 1;
	append(line, size, ",\"%s\":[", key);
	for (; route; route = route->next, first = 0) {
		append(line, size, first ? "" : ",");
		append_text(line, size, route->route);
	}
	append(line, size, "]");
}

static char *describe(void)
{
	static char line[262144];
	const struct oc_ip_info *info;
	int i;
	line[0] = 0;
	if (openconnect_get_ip_info(vpn, &info, NULL, NULL))
		return line;
	append(line, sizeof(line), "\"address\":");
	append_text(line, sizeof(line), info->addr);
	append(line, sizeof(line), ",\"mtu\":%d,\"dns\":[", info->mtu);
	for (i = 0; i < 3 && info->dns[i]; i++) {
		append(line, sizeof(line), i ? "," : "");
		append_text(line, sizeof(line), info->dns[i]);
	}
	append(line, sizeof(line), "],\"search\":");
	append_text(line, sizeof(line), info->domain);
	append_routes(line, sizeof(line), "include", info->split_includes);
	append_routes(line, sizeof(line), "exclude", info->split_excludes);
	append_routes(line, sizeof(line), "names", info->split_dns);
	return line;
}

/* PPP is up, so the address is known. The adapter is opened, and whoever started this program sets the rest. */
static void set_up(void *data)
{
	static char line[270000];
	const char *cipher;
	(void)data;
	if (openconnect_setup_tun_device(vpn, NULL, adapter)) {
		has_no_adapter = 1;
		return;
	}
	last_report = strdup(describe());
	cipher = openconnect_get_dtls_cipher(vpn);
	line[0] = 0;
	append(line, sizeof(line), "{\"event\":\"up\",%s,\"tls\":", last_report);
	append_text(line, sizeof(line), openconnect_get_cstp_cipher(vpn));
	append(line, sizeof(line), ",\"dtls\":");
	append_text(line, sizeof(line), cipher);
	append(line, sizeof(line), ",\"expires\":%lld}", (long long)openconnect_get_auth_expiration(vpn));
	say(line);
	has_reported = 1;
}

static void reconnected(void *data)
{
	(void)data;
	/* The library asks for the settings anew and does not compare them. */
	event(last_report && !strcmp(last_report, describe()) ? "reconnected" : "settings_changed", NULL, NULL);
}

static DWORD WINAPI wait_for_end(void *data)
{
	SOCKET commands = (SOCKET)(intptr_t)data;
	char cancel = OC_CMD_CANCEL;
	char *line;
	while ((line = read_line()))
		free(line);
	send(commands, &cancel, 1, 0);
	return 0;
}

int wmain(int argc, wchar_t **argv)
{
	int result, commands, is_tunnel = argc >= 7 && !wcscmp(argv[1], L"tunnel");
	WSADATA sockets;

	if (!is_tunnel && (argc < 3 || wcscmp(argv[1], L"signin")))
		return 64;
	WSAStartup(MAKEWORD(2, 2), &sockets);
	openconnect_init_ssl();
	vpn = openconnect_vpninfo_new("Mozilla/5.0 SV1", check_certificate, NULL, answer_form, progress, NULL);
	if (!vpn || openconnect_set_protocol(vpn, "fortinet"))
		return 70;
	openconnect_set_loglevel(vpn, PRG_INFO);
	openconnect_set_system_trust(vpn, 0);
	openconnect_disable_ipv6(vpn);

	if (!is_tunnel) {
		char line[16384] = "", *url = utf8(argv[2]);
		pin = argc > 3 ? utf8(argv[3]) : NULL;
		if (openconnect_parse_url(vpn, url))
			return 64;
		result = openconnect_obtain_cookie(vpn);
		if (result) {
			event("failed", NULL, NULL);
			return 1;
		}
		append(line, sizeof(line), "{\"event\":\"signed_in\",\"host\":");
		append_text(line, sizeof(line), openconnect_get_dnsname(vpn));
		append(line, sizeof(line), ",\"port\":%d,\"address\":", openconnect_get_port(vpn));
		append_text(line, sizeof(line), openconnect_get_hostname(vpn));
		append(line, sizeof(line), ",\"pin\":");
		append_text(line, sizeof(line), openconnect_get_peer_cert_hash(vpn));
		append(line, sizeof(line), ",\"cookie\":");
		append_text(line, sizeof(line), openconnect_get_cookie(vpn));
		append(line, sizeof(line), "}");
		say(line);
		/* Not openconnect_bye(): the session is for the tunnel. */
		openconnect_vpninfo_free(vpn);
		return 0;
	}

	{
		char url[512], *cookie = read_line(), *port = utf8(argv[3]);
		name = utf8(argv[2]);
		address = utf8(argv[4]);
		pin = utf8(argv[5]);
		adapter = utf8(argv[6]);
		snprintf(url, sizeof(url), "https://%s:%s/", name, port);
		if (!cookie || openconnect_parse_url(vpn, url))
			return 64;
		openconnect_override_getaddrinfo(vpn, look_up);
		openconnect_set_cookie(vpn, cookie);
		SecureZeroMemory(cookie, strlen(cookie));
		free(cookie);
	}
	commands = openconnect_setup_cmd_pipe(vpn);
	CloseHandle(CreateThread(NULL, 0, wait_for_end, (void *)(intptr_t)commands, 0, NULL));
	result = openconnect_make_cstp_connection(vpn);
	if (result) {
		event("ended", "why", result == -EPERM ? "session_refused" : "no_connection");
		return 1;
	}
	if ((argc > 7 && !wcscmp(argv[7], L"no-dtls")) || openconnect_setup_dtls(vpn, 60))
		openconnect_disable_dtls(vpn);
	openconnect_set_setup_tun_handler(vpn, set_up);
	openconnect_set_reconnected_handler(vpn, reconnected);
	result = openconnect_mainloop(vpn, 30, RECONNECT_INTERVAL_MIN);
	event("ended", "why", result == -EINTR ? "requested" : has_no_adapter ? "no_adapter" : result == -EPERM ? "session_refused" : result == -EPIPE ? "server_ended" : !has_reported ? "not_set_up" : "connection_lost");
	openconnect_vpninfo_free(vpn);
	return result == -EINTR ? 0 : 1;
}
