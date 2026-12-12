// What a Mac starts when somebody double-clicks one of the two apps of the agent's disk image - a program of
// its own, so the app is signed like any other app and the agent beside it stays exactly the file that is
// downloaded and installed elsewhere (a bundle's main program carries the bundle's signature).
//
//   Matgate Agent.app                 starts the agent beside it (Contents/MacOS/matgate-agent): its setup window
//   Matgate Agent entfernen.app       (built with -DUNINSTALL) starts the installed agent's window for removing it
//
// clang -O2 -arch arm64 -arch x86_64 -mmacosx-version-min=11.0 [-DUNINSTALL] -o <launcher> launcher.c
#include <libgen.h>
#include <limits.h>
#include <mach-o/dyld.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

int main(void)
{
#ifdef UNINSTALL
    const char *installed = "/usr/local/lib/matgate-agent/matgate-agent";
    if (access(installed, X_OK) == 0)
    {
        char *const arguments[] = { (char *)installed, "uninstall", "--gui", NULL };
        execv(installed, arguments);
    }

    char *const dialog[] = {
        "/usr/bin/osascript", "-e",
        "display dialog \"Der Matgate Agent ist auf diesem Mac nicht installiert.\" buttons {\"OK\"} default button 1 with title \"Matgate Agent\" with icon note",
        NULL,
    };
    execv(dialog[0], dialog);
    return 1;
#else
    char path[PATH_MAX];
    uint32_t size = sizeof(path);
    if (_NSGetExecutablePath(path, &size) != 0)
    {
        return 1;
    }

    char resolved[PATH_MAX];
    if (realpath(path, resolved) == NULL)
    {
        strncpy(resolved, path, sizeof(resolved) - 1);
        resolved[sizeof(resolved) - 1] = 0;
    }

    char agent[PATH_MAX];
    snprintf(agent, sizeof(agent), "%s/matgate-agent", dirname(resolved));
    char *const arguments[] = { agent, "setup-window", NULL };
    execv(agent, arguments);
    perror(agent);
    return 1;
#endif
}
