#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#else
#include <arpa/inet.h>
#include <strings.h>
#endif
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "settings.h"

enum { NETWORKS_MOST = 1024, SEARCH_MOST = 64, NAMES_MOST = 256, LEFT_OUT_MOST = 20, NAME_LENGTH = 253 };

struct network {
	unsigned char bytes[16];
	int family, length;
};

struct left_out {
	const char *items[LEFT_OUT_MOST];
	int count;
};

static void leave_out(struct left_out *left_out, const char *item)
{
	if (left_out->count < LEFT_OUT_MOST)
		left_out->items[left_out->count++] = item;
}

/* The C library also takes 10.1, 012 or 0x7f, and means something by it that nobody has written. */
static bool read_ipv4(const char *value, unsigned char *bytes)
{
	int i, digits, number;
	for (i = 0; i < 4; i++) {
		for (digits = number = 0; *value >= '0' && *value <= '9' && digits < 4; digits++)
			number = number * 10 + *value++ - '0';
		if (!digits || number > 255 || (digits > 1 && number < (digits == 2 ? 10 : 100)) || *value != (i < 3 ? '.' : 0))
			return false;
		bytes[i] = (unsigned char)number;
		value++;
	}
	return true;
}

int network_address(const char *value, unsigned char bytes[16])
{
	memset(bytes, 0, 16);
	if (read_ipv4(value, bytes))
		return 4;
	memset(bytes, 0, 16);
	if (strlen(value) >= INET6_ADDRSTRLEN || !strchr(value, ':') || strspn(value, "0123456789abcdefABCDEF:.") != strlen(value))
		return 0;
	return inet_pton(AF_INET6, value, bytes) == 1 ? 6 : 0;
}

static void put_address(struct text *out, int family, const unsigned char *bytes)
{
	char address[INET6_ADDRSTRLEN] = "";
	inet_ntop(family == 4 ? AF_INET : AF_INET6, (void *)bytes, address, sizeof(address));
	text_add(out, address);
}

/* 0 to most, or -1. */
static int read_length(const char *value, int most)
{
	size_t length = strlen(value);
	if (!length || length > 3 || strspn(value, "0123456789") != length || (length > 1 && value[0] == '0') || atoi(value) > most)
		return -1;
	return atoi(value);
}

/* The length of a mask such as 255.255.0.0, or -1 if there are holes in it. */
static int mask_length(const unsigned char *mask, int bytes)
{
	int i, length = 0;
	bool has_ended = false;
	for (i = 0; i < bytes * 8; i++) {
		if (!(mask[i / 8] >> (7 - i % 8) & 1))
			has_ended = true;
		else if (has_ended)
			return -1;
		else
			length++;
	}
	return length;
}

/* 10.1.0.0/16, 10.1.0.0/255.255.0.0, an address alone, and the same for IPv6. */
static bool read_network(const char *value, struct network *network)
{
	char address[64];
	unsigned char mask[16];
	const char *slash = strchr(value, '/');
	size_t length = slash ? (size_t)(slash - value) : strlen(value);
	int i, bits;

	if (length >= sizeof(address))
		return false;
	memcpy(address, value, length);
	address[length] = 0;
	network->family = network_address(address, network->bytes);
	if (!network->family)
		return false;
	bits = network->family == 4 ? 32 : 128;
	if (!slash)
		network->length = bits;
	else if (network_address(slash + 1, mask) == network->family)
		network->length = mask_length(mask, bits / 8);
	else
		network->length = read_length(slash + 1, bits);
	if (network->length < 0)
		return false;
	for (i = network->length; i < bits; i++)
		network->bytes[i / 8] &= (unsigned char)~(0x80 >> i % 8);
	return true;
}

static uint32_t first(const struct network *network)
{
	return (uint32_t)network->bytes[0] << 24 | (uint32_t)network->bytes[1] << 16 | (uint32_t)network->bytes[2] << 8 | network->bytes[3];
}

static int compare(const void *one, const void *other)
{
	const struct network *a = one, *b = other;
	int order = a->family - b->family;
	if (!order)
		order = memcmp(a->bytes, b->bytes, sizeof(a->bytes));
	return order ? order : a->length - b->length;
}

/* Sorted, so that a server that sends the same in another order after a break has not changed anything. */
static const char *read_networks(const struct oc_split_include *item, bool is_exclude, struct network *networks, int *count, bool *has_ipv4, struct left_out *left_out)
{
	int i, kept = 0;

	for (*count = 0; item; item = item->next) {
		*has_ipv4 |= !strchr(item->route, ':');
		if (!read_network(item->route, &networks[*count]) || (is_exclude && !networks[*count].length)) {
			leave_out(left_out, item->route);
			continue;
		}
		if (++*count > NETWORKS_MOST)
			return is_exclude ? "too many networks outside the tunnel" : "too many networks in the tunnel";
	}
	qsort(networks, (size_t)*count, sizeof(*networks), compare);
	for (i = 0; i < *count; i++)
		if (!kept || compare(&networks[i], &networks[kept - 1]))
			networks[kept++] = networks[i];
	*count = kept;
	return NULL;
}

/* Together they are all of IPv4. They are sorted. */
static bool cover_everything(const struct network *networks, int count)
{
	uint64_t next = 0;
	int i;
	for (i = 0; i < count && networks[i].family == 4; i++) {
		uint64_t end = first(&networks[i]) + ((uint64_t)1 << (32 - networks[i].length));
		if (first(&networks[i]) > next)
			return false;
		if (end > next)
			next = end;
	}
	return next == (uint64_t)1 << 32;
}

static void put_networks(struct text *out, const char *name, const struct network *networks, int count)
{
	int i;
	text_add(out, ",\"");
	text_add(out, name);
	text_add(out, "\":[");
	for (i = 0; i < count; i++) {
		text_add(out, i ? ",\"" : "\"");
		put_address(out, networks[i].family, networks[i].bytes);
		text_add(out, "/");
		text_number(out, networks[i].length);
		text_add(out, "\"");
	}
	text_add(out, "]");
}

/* A domain name in small letters, without *. or a dot before it and without a dot after it. */
static bool read_name(const char *value, size_t length, char name[NAME_LENGTH + 1])
{
	size_t i, label = 0;
	if (length > 1 && value[0] == '*' && value[1] == '.')
		value += 2, length -= 2;
	else if (length && value[0] == '.')
		value++, length--;
	if (length && value[length - 1] == '.')
		length--;
	if (!length || length > NAME_LENGTH)
		return false;
	for (i = 0; i < length; i++) {
		char c = value[i];
		bool is_last = i + 1 == length || value[i + 1] == '.';
		if (c >= 'A' && c <= 'Z')
			c += 'a' - 'A';
		if (c == '.') {
			if (!label)
				return false;
			label = 0;
		} else if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || (c == '-' && label && !is_last)) || ++label > 63)
			return false;
		name[i] = c;
	}
	name[length] = 0;
	return label > 0 && !secret_is_in(name);
}

struct names {
	char (*items)[NAME_LENGTH + 1];
	int count, most;
};

/* One header can have several, with commas, semicolons or blanks between them. */
static bool read_names(const char *value, struct names *names, struct left_out *left_out)
{
	int i;
	while (*(value += strspn(value, " ,;"))) {
		size_t length = strcspn(value, " ,;");
		char name[NAME_LENGTH + 1];
		if (!read_name(value, length, name))
			/* With what follows it. It is for the log. */
			leave_out(left_out, value);
		else {
			for (i = 0; i < names->count && strcmp(names->items[i], name); i++)
				;
			if (i == names->count) {
				if (names->count == names->most)
					return false;
				strcpy(names->items[names->count++], name);
			}
		}
		value += length;
	}
	return true;
}

static int compare_names(const void *one, const void *other)
{
	return strcmp(one, other);
}

static void put_names(struct text *out, const char *name, const struct names *names)
{
	int i;
	text_add(out, ",\"");
	text_add(out, name);
	text_add(out, "\":[");
	for (i = 0; i < names->count; i++) {
		text_add(out, i ? ",\"" : "\"");
		text_add(out, names->items[i]);
		text_add(out, "\"");
	}
	text_add(out, "]");
}

const char *settings_option(const struct oc_vpn_option *options, const char *name)
{
	for (; options; options = options->next)
		if (!strcasecmp(options->option, name))
			return options->value;
	return NULL;
}

static void put_dns(struct text *out, const struct oc_ip_info *info, struct left_out *left_out)
{
	static const unsigned char nothing[16];
	unsigned char seen[3][16];
	int families[3], count = 0, i, j;

	text_add(out, ",\"dns\":[");
	for (i = 0; i < 3 && info->dns[i]; i++) {
		families[count] = network_address(info->dns[i], seen[count]);
		if (!families[count] || !memcmp(seen[count], nothing, 16)) {
			leave_out(left_out, info->dns[i]);
			continue;
		}
		for (j = 0; j < count && (families[j] != families[count] || memcmp(seen[j], seen[count], 16)); j++)
			;
		if (j < count)
			continue;
		text_add(out, count ? ",\"" : "\"");
		put_address(out, families[count], seen[count]);
		text_add(out, "\"");
		count++;
	}
	text_add(out, "]");
}

const char *settings_describe(struct text *out, const struct oc_ip_info *info, const struct oc_vpn_option *options)
{
	unsigned char address[16], mask[16];
	int prefix = 32, includes, excludes, i;
	bool has_ipv4 = false, has_excluded = false, is_full;
	struct left_out left_out = { .count = 0 };
	struct network *networks = malloc(2 * (NETWORKS_MOST + 1) * sizeof(*networks)), *outside = networks ? networks + NETWORKS_MOST + 1 : NULL;
	struct names search = { malloc(SEARCH_MOST * (NAME_LENGTH + 1)), 0, SEARCH_MOST }, names = { malloc(NAMES_MOST * (NAME_LENGTH + 1)), 0, NAMES_MOST };
	const struct oc_split_include *item;
	const char *problem = NULL, *all = settings_option(options, "X-CSTP-Tunnel-All-DNS");

	if (!networks || !search.items || !names.items) {
		problem = "no memory";
		goto end;
	}
	if (!info->addr || network_address(info->addr, address) != 4) {
		problem = "no IPv4 address";
		goto end;
	}
	/* 0.0.0.0/8, this computer itself, and everything that is not one computer. */
	if (!address[0] || address[0] == 127 || address[0] >= 224) {
		problem = "an address that no computer can have";
		goto end;
	}
	if (info->netmask) {
		prefix = network_address(info->netmask, mask) == 4 ? mask_length(mask, 4) : -1;
		if (prefix < 1) {
			prefix = 32;
			leave_out(&left_out, info->netmask);
		}
	}
	if ((problem = read_networks(info->split_includes, false, networks, &includes, &has_ipv4, &left_out))
		|| (problem = read_networks(info->split_excludes, true, outside, &excludes, &has_excluded, &left_out)))
		goto end;
	/* A server whose networks are all unreadable did not mean everything. */
	is_full = !has_ipv4 || cover_everything(networks, includes);
	if (info->domain && !read_names(info->domain, &search, &left_out)) {
		problem = "too many search domains";
		goto end;
	}
	for (item = info->split_dns; item; item = item->next)
		if (!read_names(item->route, &names, &left_out)) {
			problem = "too many names for split DNS";
			goto end;
		}
	qsort(names.items, (size_t)names.count, sizeof(*names.items), compare_names);

	text_add(out, "\"address\":\"");
	put_address(out, 4, address);
	text_add(out, "\",\"prefix\":");
	text_number(out, prefix);
	text_add(out, is_full ? ",\"full\":true" : ",\"full\":false");
	put_networks(out, "include", networks, includes);
	put_networks(out, "exclude", outside, excludes);
	put_dns(out, info, &left_out);
	put_names(out, "search", &search);
	put_names(out, "names", &names);
	text_add(out, all && !strcasecmp(all, "true") ? ",\"all_names\":true" : ",\"all_names\":false");
	text_add(out, ",\"left_out\":[");
	for (i = 0; i < left_out.count; i++) {
		text_add(out, i ? "," : "");
		text_string(out, left_out.items[i], 64, false);
	}
	text_add(out, "]");
	if (out->is_broken)
		problem = "too much of everything";
end:
	free(networks);
	free(search.items);
	free(names.items);
	return problem;
}

static int hexadecimal(char c)
{
	return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
}

char *settings_banner(const struct oc_vpn_option *options)
{
	const char *value = settings_option(options, "X-CSTP-Banner");
	char *result = value ? malloc(strlen(value) + 1) : NULL, *out = result;
	if (!result)
		return NULL;
	while (*value) {
		int high = *value == '%' ? hexadecimal(value[1]) : -1, low = high < 0 ? -1 : hexadecimal(value[2]);
		if (low < 0)
			*out++ = *value++;
		else {
			*out++ = (char)(high << 4 | low ? high << 4 | low : ' ');
			value += 3;
		}
	}
	*out = 0;
	return result;
}
