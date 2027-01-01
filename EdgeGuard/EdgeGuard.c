#include <ntddk.h>

#define EG_PREFIX "EdgeGuard: "

/* Only this image is ever considered. Full NT path is scanned for this. */
static const CHAR gImageNeedle[] = "msedge.exe";

/* Child-process marker: the real Chromium "--type=" switch. Matched at a token
   boundary (EgUnicodeHasSwitchAsciiCI), never as a raw substring. */
static const CHAR gChildMarker[] = "--type=";

/*
 * Switches that disrupt extension-level blocking. All lower-case ASCII; matched
 * case-insensitively as BROAD SUBSTRINGS of the TOP-LEVEL command line.
 *
 * Broad substring is deliberate here (the --type gate, by contrast, is token-
 * precise). For a strict self-binding device the error costs are asymmetric: a
 * false NEGATIVE on this list lets a bypass through, whereas a false POSITIVE
 * merely blocks an odd launch you can retry. Substring cannot miss a real switch
 * regardless of spelling (e.g. -inprivate vs --inprivate), quoting, or an "="
 * value -- a token parser could. So we accept the occasional over-block (a URL
 * literally containing one of these words) as the safe direction.
 *
 * Tiers: A = keep, B = keep/aware, C = intentional single-profile enforcement,
 * D = redundant with your existing Edge policy. Delete any line to stop blocking
 * that switch; the array length is computed automatically.
 */
static const CHAR* const gBlockedFlags[] = {
    /* A */ "disable-extensions",   /* --disable-extensions ; also --disable-extensions-except= */
    /* A */ "load-extension",       /* --load-extension=<unpacked path> */
    /* B */ "remote-debugging",     /* --remote-debugging-port / --remote-debugging-pipe */
    /* B */ "headless",             /* --headless[=new] */
    /* --user-data-dir intentionally NOT blocked: the Edge "UserDataDir" mandatory
       policy (HKLM\SOFTWARE\Policies\Microsoft\Edge\UserDataDir) overrides the flag
       on Windows, so it can't redirect the profile root. */
    /* C */ "profile-directory",    /* INTENTIONAL single-profile enforcement (by design,
                                       not accidental collateral): --profile-directory="X"
                                       creates/loads a fresh, default-config profile inside
                                       the managed root. No Edge policy closes this from the
                                       command line (BrowserAddProfileEnabled is UI-only;
                                       UserDataDir only fixes the root), so the driver is the
                                       only control. This does disable profile-specific
                                       shortcuts -- which is the wanted behaviour here. */
    /* D */ "inprivate",            /* -inprivate ; already disabled by InPrivateModeAvailability=1 */
};

DRIVER_INITIALIZE DriverEntry;
DRIVER_UNLOAD     EgUnload;

/*
 * Case-insensitive search for an ASCII (lower-case) needle inside a counted
 * UNICODE_STRING. Safe against NULL pointers and non-NUL-terminated buffers:
 * we only ever read (Length / sizeof(WCHAR)) characters.
 */
static BOOLEAN EgUnicodeContainsAsciiCI(_In_opt_ PCUNICODE_STRING str,
    _In_z_ const CHAR* needleLower)
{
    if (str == NULL || str->Buffer == NULL) {
        return FALSE;
    }

    SIZE_T needleLen = 0;
    while (needleLower[needleLen] != '\0') {
        needleLen++;
    }
    if (needleLen == 0) {
        return TRUE;
    }

    const USHORT haystackChars = (USHORT)(str->Length / sizeof(WCHAR));
    if ((SIZE_T)haystackChars < needleLen) {
        return FALSE;
    }

    for (USHORT start = 0; (SIZE_T)start + needleLen <= (SIZE_T)haystackChars; start++) {
        SIZE_T k = 0;
        for (; k < needleLen; k++) {
            WCHAR c = str->Buffer[start + k];
            if (c >= L'A' && c <= L'Z') {
                c = (WCHAR)(c - L'A' + L'a');           /* fold ASCII upper -> lower */
            }
            if (c != (WCHAR)(UCHAR)needleLower[k]) {
                break;
            }
        }
        if (k == needleLen) {
            return TRUE;
        }
    }
    return FALSE;
}

/*
 * Like EgUnicodeContainsAsciiCI, but only matches when the needle BEGINS a
 * command-line token: the character before it must be whitespace or a double
 * quote (or it is at the very start). This distinguishes a real "--type="
 * switch (always space-preceded in Chromium child command lines) from the same
 * characters embedded in a URL or path value, e.g. https://x/?a=--type=.
 * Used ONLY for the child-process gate, where a false match would wrongly let a
 * top-level launch skip inspection.
 */
static BOOLEAN EgUnicodeHasSwitchAsciiCI(_In_opt_ PCUNICODE_STRING str,
    _In_z_ const CHAR* needleLower)
{
    if (str == NULL || str->Buffer == NULL) {
        return FALSE;
    }

    SIZE_T needleLen = 0;
    while (needleLower[needleLen] != '\0') {
        needleLen++;
    }
    if (needleLen == 0) {
        return TRUE;
    }

    const USHORT haystackChars = (USHORT)(str->Length / sizeof(WCHAR));
    if ((SIZE_T)haystackChars < needleLen) {
        return FALSE;
    }

    for (USHORT start = 0; (SIZE_T)start + needleLen <= (SIZE_T)haystackChars; start++) {
        if (start != 0) {
            const WCHAR prev = str->Buffer[start - 1];
            if (prev != L' ' && prev != L'\t' && prev != L'"') {
                continue;                                  /* not at a token boundary */
            }
        }
        SIZE_T k = 0;
        for (; k < needleLen; k++) {
            WCHAR c = str->Buffer[start + k];
            if (c >= L'A' && c <= L'Z') {
                c = (WCHAR)(c - L'A' + L'a');
            }
            if (c != (WCHAR)(UCHAR)needleLower[k]) {
                break;
            }
        }
        if (k == needleLen) {
            return TRUE;
        }
    }
    return FALSE;
}

/* Runs at PASSIVE_LEVEL, in the context of the creating thread. */
static VOID EgCreateProcessNotifyEx(_Inout_ PEPROCESS Process,
    _In_ HANDLE ProcessId,
    _Inout_opt_ PPS_CREATE_NOTIFY_INFO CreateInfo)
{
    UNREFERENCED_PARAMETER(Process);
    UNREFERENCED_PARAMETER(ProcessId);

    /* CreateInfo == NULL => a process is exiting; nothing to do. */
    if (CreateInfo == NULL) {
        return;
    }

    /* 1) Most process creations are not Edge at all -> cheapest early-out. */
    if (!EgUnicodeContainsAsciiCI(CreateInfo->ImageFileName, gImageNeedle)) {
        return;
    }

    /* 2) Skip Edge CHILD processes (renderer/gpu/utility/crashpad/...).
       They carry a real "--type=" switch and inherit flags like --user-data-dir;
       touching them would break Edge. TOKEN-boundary match (not raw substring) so
       a URL/value containing "--type=" (e.g. https://x/?a=--type=) can't disguise
       a top-level launch as a child. Only the top-level launch reaches step 3. */
    if (EgUnicodeHasSwitchAsciiCI(CreateInfo->CommandLine, gChildMarker)) {
        return;
    }

    /* 3) Top-level msedge.exe launch: deny if it carries any disruptive flag. */
    for (ULONG i = 0; i < ARRAYSIZE(gBlockedFlags); i++) {
        if (EgUnicodeContainsAsciiCI(CreateInfo->CommandLine, gBlockedFlags[i])) {
            /* Use STATUS_ACCESS_DISABLED_NO_SAFER_UI_BY_POLICY instead to
               suppress the shell's "access denied" popup. */
            CreateInfo->CreationStatus = STATUS_ACCESS_DENIED;   /* noisy: shell shows an access-denied error */
            DbgPrint(EG_PREFIX "BLOCKED top-level msedge.exe (flag: %s) cmdline: %wZ\n",
                gBlockedFlags[i], CreateInfo->CommandLine);
            return;
        }
    }
}

VOID EgUnload(_In_ PDRIVER_OBJECT DriverObject)
{
    UNREFERENCED_PARAMETER(DriverObject);
    /* MUST deregister before unload. MUST NOT be called from inside the callback. */
    PsSetCreateProcessNotifyRoutineEx(EgCreateProcessNotifyEx, TRUE);
    DbgPrint(EG_PREFIX "Unloaded.\n");
}

NTSTATUS DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    UNREFERENCED_PARAMETER(RegistryPath);

    DriverObject->DriverUnload = EgUnload;

    NTSTATUS status = PsSetCreateProcessNotifyRoutineEx(EgCreateProcessNotifyEx, FALSE);
    if (!NT_SUCCESS(status)) {
        /* 0xC0000022 => missing /INTEGRITYCHECK, unsigned image, or testsigning off. */
        DbgPrint(EG_PREFIX "Registration FAILED: 0x%08X\n", status);
        return status;
    }

    DbgPrint(EG_PREFIX "Loaded; monitoring top-level msedge.exe launches.\n");
    return STATUS_SUCCESS;
}
