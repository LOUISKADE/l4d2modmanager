// Pure decision policy for SafehouseLauncher.
// Shared verbatim between launcher.c and tests/SafehouseLauncher.Tests/policy_tests.c
// so tests exercise the exact shipping classification and action ordering.
#ifndef SAFEHOUSE_LAUNCHER_POLICY_H
#define SAFEHOUSE_LAUNCHER_POLICY_H

#include <windows.h>
#include <wctype.h>

enum mode { NORMAL, SAFE, SOFTWARE, DIAGNOSE, CHECK };

enum result {
    READY = 0,
    BAD_ARGS = 40,
    WRONG_TARGET = 41,
    SQLITE_ERROR = 42,
    MISSING = 50,
    WRONG_FILE,
    NO_TEMP,
    CREATE_ERROR,
    BEFORE_WINDOW,
    STILL_STARTING,
    WAIT_ERROR,
    CONTROL_ERROR,
    BAD_BUNDLE
};

enum {
    EXIT_STORAGE_UNAVAILABLE = 28,
    EXIT_UI_BEFORE_FRAME = 29,
    EXIT_BUNDLE_EXTRACT_FAILURE = 0x8000809Fu,
    EXIT_BUNDLE_EXTRACT_IO_ERROR = 0x800080A0u,
    EXIT_COR_EXECUTION_ENGINE = 0x80131506u,
    EXIT_CLR_EXCEPTION = 0xE0434352u,
    EXIT_DLL_NOT_FOUND = 0xC0000135u,
    EXIT_INVALID_IMAGE_FORMAT = 0xC000007Bu
};

enum install_kind {
    INSTALL_UNKNOWN = 0,
    INSTALL_PORTABLE,
    INSTALL_REGISTERED,
    INSTALL_STANDALONE
};

enum storage_kind {
    STORAGE_LOCALAPPDATA = 0,
    STORAGE_PORTABLE,
    STORAGE_ENV_OVERRIDE
};

static inline BOOL has_storage_override(const WCHAR *value)
{
    if (!value) return FALSE;
    while (*value && iswspace(*value)) ++value;
    return *value != 0;
}

enum action_id {
    ACT_SAFE_MODE = 101,
    ACT_SOFTWARE = 102,
    ACT_DIAGNOSE = 103,
    ACT_ALT_CACHE = 104,
    ACT_COMPAT_GUIDE = 105,
    ACT_COPY_DIAG = 106
};

enum failure_kind {
    FAIL_NONE = 0,
    FAIL_EXTRACTION,
    FAIL_STORAGE,
    FAIL_UI_BEFORE_FRAME,
    FAIL_UNCERTAIN,
    FAIL_MISSING_OR_INVALID,
    FAIL_WRONG_TARGET,
    FAIL_SQLITE,
    FAIL_BAD_ARGS,
    FAIL_CREATE_ERROR,
    FAIL_PRE_MANAGED_CET_SUSPECT,
    FAIL_PRE_MANAGED_COMPAT_EXIT,
    FAIL_PRE_MANAGED_MISSING_DEP,
    FAIL_PRE_MANAGED_UNKNOWN,
    FAIL_POST_MANAGED_EXIT,
    FAIL_CONTROL
};

typedef struct LauncherContext {
    enum mode mode;
    int status;
    DWORD childCode;
    DWORD osError;
    int tmpStatus;
    BOOL managedReached;
    BOOL compat;
    BOOL localCache;
    enum install_kind installKind;
    enum storage_kind storageKind;
} LauncherContext;

#define MAX_LAUNCHER_ACTIONS 5

typedef struct LauncherPlan {
    enum failure_kind kind;
    int actions[MAX_LAUNCHER_ACTIONS];
    UINT actionCount;
} LauncherPlan;

static inline BOOL isExtractionExitCode(DWORD code)
{
    return code == EXIT_BUNDLE_EXTRACT_FAILURE || code == EXIT_BUNDLE_EXTRACT_IO_ERROR;
}

static inline void planAddAction(LauncherPlan *plan, int action)
{
    if (plan->actionCount >= MAX_LAUNCHER_ACTIONS) return;
    for (UINT i = 0; i < plan->actionCount; i++) {
        if (plan->actions[i] == action) return;
    }
    plan->actions[plan->actionCount++] = action;
}

static inline LauncherPlan buildLauncherPlan(const LauncherContext *ctx)
{
    LauncherPlan plan = {0};

    if (ctx->status == STILL_STARTING || ctx->status == WAIT_ERROR) {
        plan.kind = FAIL_UNCERTAIN;
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == NO_TEMP || ctx->status == BAD_BUNDLE ||
        (ctx->status == BEFORE_WINDOW && !ctx->managedReached && isExtractionExitCode(ctx->childCode))) {
        plan.kind = FAIL_EXTRACTION;
        if (!ctx->localCache) planAddAction(&plan, ACT_ALT_CACHE);
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == EXIT_STORAGE_UNAVAILABLE) {
        plan.kind = FAIL_STORAGE;
        if (ctx->mode != SAFE) planAddAction(&plan, ACT_SAFE_MODE);
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == EXIT_UI_BEFORE_FRAME) {
        plan.kind = FAIL_UI_BEFORE_FRAME;
        if (ctx->mode != SAFE) planAddAction(&plan, ACT_SAFE_MODE);
        if (ctx->mode != SOFTWARE) planAddAction(&plan, ACT_SOFTWARE);
        if (ctx->mode != DIAGNOSE) planAddAction(&plan, ACT_DIAGNOSE);
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == SQLITE_ERROR) {
        plan.kind = FAIL_SQLITE;
        if (ctx->mode != SAFE) planAddAction(&plan, ACT_SAFE_MODE);
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == READY) {
        plan.kind = FAIL_NONE;
        if (ctx->mode != SAFE) planAddAction(&plan, ACT_SAFE_MODE);
        if (ctx->mode != SOFTWARE) planAddAction(&plan, ACT_SOFTWARE);
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == MISSING || ctx->status == WRONG_FILE) {
        plan.kind = FAIL_MISSING_OR_INVALID;
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == WRONG_TARGET) {
        plan.kind = FAIL_WRONG_TARGET;
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == BAD_ARGS) {
        plan.kind = FAIL_BAD_ARGS;
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == CREATE_ERROR) {
        plan.kind = FAIL_CREATE_ERROR;
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    if (ctx->status == BEFORE_WINDOW) {
        // A CLR exception may escape before the application can signal its first managed step.
        if (!ctx->managedReached && ctx->childCode != EXIT_CLR_EXCEPTION) {
            if (!ctx->localCache && ctx->tmpStatus != READY) {
                planAddAction(&plan, ACT_ALT_CACHE);
            }
            if (ctx->childCode == EXIT_COR_EXECUTION_ENGINE) {
                if (!ctx->compat) {
                    plan.kind = FAIL_PRE_MANAGED_CET_SUSPECT;
                    planAddAction(&plan, ACT_COMPAT_GUIDE);
                    planAddAction(&plan, ACT_COPY_DIAG);
                } else {
                    plan.kind = FAIL_PRE_MANAGED_COMPAT_EXIT;
                    planAddAction(&plan, ACT_COPY_DIAG);
                }
                return plan;
            }
            if (ctx->childCode == EXIT_DLL_NOT_FOUND || ctx->childCode == EXIT_INVALID_IMAGE_FORMAT) {
                plan.kind = FAIL_PRE_MANAGED_MISSING_DEP;
                planAddAction(&plan, ACT_COPY_DIAG);
                return plan;
            }
            plan.kind = FAIL_PRE_MANAGED_UNKNOWN;
            planAddAction(&plan, ACT_COPY_DIAG);
            if (!ctx->compat) planAddAction(&plan, ACT_COMPAT_GUIDE);
            if (ctx->mode != DIAGNOSE) planAddAction(&plan, ACT_DIAGNOSE);
            return plan;
        }

        plan.kind = FAIL_POST_MANAGED_EXIT;
        if (!ctx->localCache && ctx->tmpStatus != READY) {
            planAddAction(&plan, ACT_ALT_CACHE);
        }
        if (ctx->mode != SAFE) planAddAction(&plan, ACT_SAFE_MODE);
        if (ctx->mode != SOFTWARE) planAddAction(&plan, ACT_SOFTWARE);
        if (ctx->mode != DIAGNOSE) planAddAction(&plan, ACT_DIAGNOSE);
        planAddAction(&plan, ACT_COPY_DIAG);
        return plan;
    }

    plan.kind = FAIL_CONTROL;
    planAddAction(&plan, ACT_COPY_DIAG);
    return plan;
}

#endif
