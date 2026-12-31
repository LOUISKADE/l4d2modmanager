// Unit tests for the exact shipping SafehouseLauncher decision policy.
// Compiled and executed directly against src/SafehouseLauncher/launcher_policy.h.
#include <stdio.h>
#include <stdlib.h>
#include "../../src/SafehouseLauncher/launcher_policy.h"

static int g_failures = 0;

static void check_cond(int cond, const char *name, int line)
{
    if (!cond) {
        fprintf(stderr, "FAIL line %d: %s\n", line, name);
        g_failures++;
    }
}

#define CHECK(expr) check_cond((expr), #expr, __LINE__)

static int has_action(const LauncherPlan *p, int action)
{
    for (UINT i = 0; i < p->actionCount; i++) {
        if (p->actions[i] == action) return 1;
    }
    return 0;
}

static LauncherContext base_ctx(void)
{
    LauncherContext c = {
        .mode = NORMAL,
        .status = BEFORE_WINDOW,
        .childCode = 0,
        .osError = 0,
        .tmpStatus = READY,
        .managedReached = FALSE,
        .compat = FALSE,
        .localCache = FALSE,
        .installKind = INSTALL_REGISTERED,
        .storageKind = STORAGE_LOCALAPPDATA
    };
    return c;
}

int main(void)
{
    CHECK(!has_storage_override(NULL));
    CHECK(!has_storage_override(L""));
    CHECK(!has_storage_override(L"  \t   "));
    CHECK(has_storage_override(L"  C:\\Portable"));
    // 1. Standard + pre-managed 0x80131506: must NOT push safe-mode / software / diagnose.
    {
        LauncherContext c = base_ctx();
        c.childCode = EXIT_COR_EXECUTION_ENGINE;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_PRE_MANAGED_CET_SUSPECT);
        CHECK(p.actionCount == 2);
        CHECK(p.actions[0] == ACT_COMPAT_GUIDE);
        CHECK(p.actions[1] == ACT_COPY_DIAG);
        CHECK(!has_action(&p, ACT_SAFE_MODE));
        CHECK(!has_action(&p, ACT_SOFTWARE));
        CHECK(!has_action(&p, ACT_DIAGNOSE));
    }

    // 2. Compatibility + pre-managed 0x80131506: must NOT recommend switching to compatibility again.
    {
        LauncherContext c = base_ctx();
        c.compat = TRUE;
        c.childCode = EXIT_COR_EXECUTION_ENGINE;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_PRE_MANAGED_COMPAT_EXIT);
        CHECK(p.actionCount == 1);
        CHECK(p.actions[0] == ACT_COPY_DIAG);
        CHECK(!has_action(&p, ACT_COMPAT_GUIDE));
        CHECK(!has_action(&p, ACT_SAFE_MODE));
    }

    // 3. Same 0x80131506 AFTER entering managed code: must offer safe-mode / software / diagnose.
    {
        LauncherContext c = base_ctx();
        c.managedReached = TRUE;
        c.childCode = EXIT_COR_EXECUTION_ENGINE;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_POST_MANAGED_EXIT);
        CHECK(has_action(&p, ACT_SAFE_MODE));
        CHECK(has_action(&p, ACT_SOFTWARE));
        CHECK(has_action(&p, ACT_DIAGNOSE));
        CHECK(has_action(&p, ACT_COPY_DIAG));
        CHECK(!has_action(&p, ACT_COMPAT_GUIDE));
    }

    // 4. Real CoreHost extraction exit codes (0x8000809F / 0x800080A0) with tmpStatus == READY.
    // Must still offer ACT_ALT_CACHE first and never mislead with safe-mode/software.
    {
        DWORD codes[] = { EXIT_BUNDLE_EXTRACT_FAILURE, EXIT_BUNDLE_EXTRACT_IO_ERROR };
        for (size_t i = 0; i < 2; i++) {
            LauncherContext c = base_ctx();
            c.childCode = codes[i];
            c.tmpStatus = READY;
            LauncherPlan p = buildLauncherPlan(&c);
            CHECK(p.kind == FAIL_EXTRACTION);
            CHECK(p.actionCount == 2);
            CHECK(p.actions[0] == ACT_ALT_CACHE);
            CHECK(p.actions[1] == ACT_COPY_DIAG);
            CHECK(!has_action(&p, ACT_SAFE_MODE));
            CHECK(!has_action(&p, ACT_SOFTWARE));

            // After user already retried with localCache, must NOT loop ACT_ALT_CACHE.
            c.localCache = TRUE;
            LauncherPlan p2 = buildLauncherPlan(&c);
            CHECK(p2.kind == FAIL_EXTRACTION);
            CHECK(!has_action(&p2, ACT_ALT_CACHE));
            CHECK(has_action(&p2, ACT_COPY_DIAG));
        }
    }

    // 5. NO_TEMP / BAD_BUNDLE probe failures.
    {
        int statuses[] = { NO_TEMP, BAD_BUNDLE };
        for (size_t i = 0; i < 2; i++) {
            LauncherContext c = base_ctx();
            c.status = statuses[i];
            c.tmpStatus = statuses[i];
            LauncherPlan p = buildLauncherPlan(&c);
            CHECK(p.kind == FAIL_EXTRACTION);
            CHECK(p.actions[0] == ACT_ALT_CACHE);
            CHECK(!has_action(&p, ACT_SAFE_MODE));
        }
    }

    // 6. Storage unavailable (exit 28): only safe-mode + copy-diag; NO software-rendering / diagnose.
    {
        LauncherContext c = base_ctx();
        c.status = EXIT_STORAGE_UNAVAILABLE;
        c.managedReached = TRUE;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_STORAGE);
        CHECK(p.actionCount == 2);
        CHECK(p.actions[0] == ACT_SAFE_MODE);
        CHECK(p.actions[1] == ACT_COPY_DIAG);
        CHECK(!has_action(&p, ACT_SOFTWARE));
        CHECK(!has_action(&p, ACT_DIAGNOSE));
    }

    // 7. Unhandled UI exception before first frame (exit 29).
    {
        LauncherContext c = base_ctx();
        c.status = EXIT_UI_BEFORE_FRAME;
        c.managedReached = TRUE;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_UI_BEFORE_FRAME);
        CHECK(has_action(&p, ACT_SAFE_MODE));
        CHECK(has_action(&p, ACT_SOFTWARE));
        CHECK(has_action(&p, ACT_DIAGNOSE));
        CHECK(has_action(&p, ACT_COPY_DIAG));
    }

    // 8. Missing dependency pre-managed codes.
    {
        DWORD codes[] = { EXIT_DLL_NOT_FOUND, EXIT_INVALID_IMAGE_FORMAT };
        for (size_t i = 0; i < 2; i++) {
            LauncherContext c = base_ctx();
            c.childCode = codes[i];
            LauncherPlan p = buildLauncherPlan(&c);
            CHECK(p.kind == FAIL_PRE_MANAGED_MISSING_DEP);
            CHECK(has_action(&p, ACT_COPY_DIAG));
            CHECK(!has_action(&p, ACT_COMPAT_GUIDE));
            CHECK(!has_action(&p, ACT_SAFE_MODE));
        }
    }

    // 9. Unknown pre-managed exit code: never diagnose as CET suspect, keep diagnostics + guide.
    {
        LauncherContext c = base_ctx();
        c.childCode = 73;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_PRE_MANAGED_UNKNOWN);
        CHECK(has_action(&p, ACT_COPY_DIAG));
        CHECK(has_action(&p, ACT_COMPAT_GUIDE));
        CHECK(has_action(&p, ACT_DIAGNOSE));
    }

    // 10. Uncertain states (STILL_STARTING / WAIT_ERROR): must NEVER offer relaunch actions.
    {
        int statuses[] = { STILL_STARTING, WAIT_ERROR };
        for (size_t i = 0; i < 2; i++) {
            LauncherContext c = base_ctx();
            c.status = statuses[i];
            LauncherPlan p = buildLauncherPlan(&c);
            CHECK(p.kind == FAIL_UNCERTAIN);
            CHECK(p.actionCount == 1);
            CHECK(p.actions[0] == ACT_COPY_DIAG);
        }
    }

    // 11. SQLite failure (42), missing (50), wrong file (51), READY (DIAGNOSE).
    {
        LauncherContext c = base_ctx();
        c.status = SQLITE_ERROR;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_SQLITE);
        CHECK(has_action(&p, ACT_SAFE_MODE));
        CHECK(has_action(&p, ACT_COPY_DIAG));
        CHECK(!has_action(&p, ACT_SOFTWARE));

        c.status = MISSING;
        p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_MISSING_OR_INVALID);
        CHECK(p.actionCount == 1 && p.actions[0] == ACT_COPY_DIAG);

        c.status = WRONG_FILE;
        p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_MISSING_OR_INVALID);
        CHECK(p.actionCount == 1 && p.actions[0] == ACT_COPY_DIAG);

        c.mode = DIAGNOSE;
        c.status = READY;
        p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_NONE);
        CHECK(has_action(&p, ACT_SAFE_MODE));
        CHECK(has_action(&p, ACT_SOFTWARE));
        CHECK(has_action(&p, ACT_COPY_DIAG));
    }

    // Diagnostics retain managed-entry evidence, even for an engine failure code.
    {
        LauncherContext c = base_ctx();
        c.mode = DIAGNOSE;
        c.childCode = EXIT_COR_EXECUTION_ENGINE;
        c.managedReached = TRUE;
        LauncherPlan p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_POST_MANAGED_EXIT);
        CHECK(!has_action(&p, ACT_COMPAT_GUIDE));
        CHECK(!has_action(&p, ACT_DIAGNOSE));
        c.managedReached = FALSE;
        c.childCode = EXIT_CLR_EXCEPTION;
        p = buildLauncherPlan(&c);
        CHECK(p.kind == FAIL_POST_MANAGED_EXIT);
        CHECK(!has_action(&p, ACT_COMPAT_GUIDE));
        CHECK(has_action(&p, ACT_SAFE_MODE));
    }

    if (g_failures > 0) {
        fprintf(stderr, "TOTAL FAILURES: %d\n", g_failures);
        return 1;
    }
    printf("All launcher policy tests passed.\n");
    return 0;
}
