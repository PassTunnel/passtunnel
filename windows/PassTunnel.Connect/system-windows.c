#define _WIN32_WINNT 0x0a00
#include "system.h"
#include <windows.h>
#include <wincrypt.h>
#include <string.h>

/* No server needs more of us, and one that sends without end must not fill the computer. */
enum { MEMORY_MOST = 256 * 1024 * 1024 };

static HANDLE input, output;
static CRITICAL_SECTION locks[LOCKS];
static CONDITION_VARIABLE changed = CONDITION_VARIABLE_INIT;

const char *system_start(void)
{
	JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = { .BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_PROCESS_MEMORY, .ProcessMemoryLimit = MEMORY_MOST };
	HANDLE job = CreateJobObjectW(NULL, NULL);
	WSADATA sockets;
	int i;

	/* No window and no report about a crash: a report would have the memory with the secrets in it. */
	SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
	SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
	for (i = 0; i < LOCKS; i++)
		InitializeCriticalSection(&locks[i]);
	input = GetStdHandle(STD_INPUT_HANDLE);
	output = GetStdHandle(STD_OUTPUT_HANDLE);
	if (WSAStartup(MAKEWORD(2, 2), &sockets))
		return "no sockets";
	/* The handle stays open: the limit lives as long as the job. */
	if (!job || !SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits)) || !AssignProcessToJobObject(job, GetCurrentProcess()))
		return "no limit for the memory";
	return NULL;
}

_Noreturn void system_exit(int code)
{
	/* Not ExitProcess(): it waits for locks that a thread of the library can hold. */
	TerminateProcess(GetCurrentProcess(), (UINT)code);
	for (;;)
		Sleep(INFINITE);
}

int system_read(char *buffer, int size)
{
	DWORD count;
	return ReadFile(input, buffer, (DWORD)size, &count, NULL) ? (int)count : 0;
}

void system_write(const char *data, size_t length)
{
	DWORD count;
	while (length && WriteFile(output, data, (DWORD)length, &count, NULL) && count) {
		data += count;
		length -= count;
	}
}

int64_t system_now(void)
{
	return (int64_t)GetTickCount64();
}

void system_sleep(int milliseconds)
{
	Sleep((DWORD)milliseconds);
}

static DWORD WINAPI run(void *start)
{
	((void (*)(void))start)();
	return 0;
}

bool system_run(void (*start)(void))
{
	HANDLE thread = CreateThread(NULL, 0, run, (void *)start, 0, NULL);
	if (thread)
		CloseHandle(thread);
	return thread != NULL;
}

void system_lock(enum lock lock)
{
	EnterCriticalSection(&locks[lock]);
}

void system_unlock(enum lock lock)
{
	LeaveCriticalSection(&locks[lock]);
}

void system_wait_for_change(void)
{
	SleepConditionVariableCS(&changed, &locks[STATE], INFINITE);
}

void system_change(void)
{
	WakeAllConditionVariable(&changed);
}

void system_command(command_socket socket, char command)
{
	send(socket, &command, 1, 0);
}

bool system_is_tcp(int socket)
{
	int type = 0, size = sizeof(type);
	return !getsockopt((SOCKET)socket, SOL_SOCKET, SO_TYPE, (char *)&type, &size) && type == SOCK_STREAM;
}

static void get_name(PCCERT_CONTEXT certificate, DWORD whose, char *name, int size)
{
	wchar_t wide[512];
	CertGetNameStringW(certificate, CERT_NAME_SIMPLE_DISPLAY_TYPE, whose, NULL, wide, 512);
	if (!WideCharToMultiByte(CP_UTF8, 0, wide, -1, name, size, NULL, NULL))
		name[0] = 0;
}

/* The roots and the rules of Windows, and the name the user has typed. */
static DWORD verify(PCCERT_CONTEXT leaf, HCERTSTORE others, const char *host)
{
	char usage[] = szOID_PKIX_KP_SERVER_AUTH, *usages[] = { usage };
	CERT_CHAIN_PARA want = { .cbSize = sizeof(want) };
	PCCERT_CHAIN_CONTEXT chain = NULL;
	wchar_t name[256];
	SSL_EXTRA_CERT_CHAIN_POLICY_PARA tls = { .cbSize = sizeof(tls), .dwAuthType = AUTHTYPE_SERVER, .pwszServerName = name };
	CERT_CHAIN_POLICY_PARA policy = { .cbSize = sizeof(policy), .pvExtraPolicyPara = &tls };
	CERT_CHAIN_POLICY_STATUS status = { .cbSize = sizeof(status) };
	DWORD error;

	want.RequestedUsage.dwType = USAGE_MATCH_TYPE_OR;
	want.RequestedUsage.Usage.cUsageIdentifier = 1;
	want.RequestedUsage.Usage.rgpszUsageIdentifier = usages;
	if (!MultiByteToWideChar(CP_UTF8, 0, host, -1, name, 256))
		return GetLastError();
	/* Without AIA: nothing is fetched from an address that an unknown certificate names. */
	if (!CertGetCertificateChain(NULL, leaf, NULL, others, &want, CERT_CHAIN_DISABLE_AIA, NULL, &chain))
		return GetLastError();
	error = CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_SSL, chain, &policy, &status) ? status.dwError : GetLastError();
	CertFreeCertificateChain(chain);
	return error;
}

static enum trust meaning(DWORD error)
{
	switch (error) {
	case 0:
		return TRUSTED;
	case CERT_E_UNTRUSTEDROOT:
	case CERT_E_UNTRUSTEDCA:
	case CERT_E_CHAINING:
		return UNKNOWN_ISSUER;
	case CERT_E_CN_NO_MATCH:
		return WRONG_NAME;
	case CERT_E_EXPIRED:
	case CERT_E_VALIDITYPERIODNESTING:
		return EXPIRED;
	case CERT_E_REVOKED:
	case CRYPT_E_REVOKED:
		return REVOKED;
	default:
		return OTHER_PROBLEM;
	}
}

void system_judge(struct openconnect_info *vpn, const char *host, struct judgement *judgement)
{
	unsigned char *der = NULL;
	struct oc_cert *chain = NULL;
	int i, count, size = openconnect_get_peer_cert_DER(vpn, &der);
	HCERTSTORE others = CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, NULL);
	PCCERT_CONTEXT leaf = size > 0 ? CertCreateCertificateContext(X509_ASN_ENCODING, der, (DWORD)size) : NULL;

	*judgement = (struct judgement){ .trust = OTHER_PROBLEM, .error = CRYPT_E_NOT_FOUND };
	if (size > 0)
		openconnect_free_cert_info(vpn, der);
	if (leaf && others) {
		count = openconnect_get_peer_cert_chain(vpn, &chain);
		if (count > 0) {
			for (i = 0; i < count; i++)
				CertAddEncodedCertificateToStore(others, X509_ASN_ENCODING, chain[i].der_data, (DWORD)chain[i].der_len, CERT_STORE_ADD_USE_EXISTING, NULL);
			openconnect_free_peer_cert_chain(vpn, chain);
		}
		get_name(leaf, 0, judgement->subject, sizeof(judgement->subject));
		get_name(leaf, CERT_NAME_ISSUER_FLAG, judgement->issuer, sizeof(judgement->issuer));
		judgement->error = host ? verify(leaf, others, host) : 0;
		judgement->trust = meaning(judgement->error);
	}
	if (leaf)
		CertFreeCertificateContext(leaf);
	if (others)
		CertCloseStore(others, 0);
}
