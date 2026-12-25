/* What the server wants of the network, checked and written in one form. */
#pragma once
#ifdef _WIN32
/* openconnect.h does not say itself that it needs this one. */
#include <winsock2.h>
#endif
#include "openconnect.h"
#include "text.h"

/* The family, 4 or 6, or 0 if it is no address. Of an IPv4 address only the first four bytes are set. */
int network_address(const char *value, unsigned char bytes[16]);

/* Adds the fields of the event `up` from "address" to "left_out", without the MTU. Null, or why these settings cannot be used. */
const char *settings_describe(struct text *out, const struct oc_ip_info *info, const struct oc_vpn_option *options);
/* The value of the first header with this name, or null. */
const char *settings_option(const struct oc_vpn_option *options, const char *name);
/* The banner has %XX in it. The caller frees the result. */
char *settings_banner(const struct oc_vpn_option *options);
