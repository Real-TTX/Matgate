using Mat.Remote.Contracts.Desk;

namespace Matgate.Agent.Desk;

// A desk host on the console, to try it out: `matgate-agent desk --server https://desk.example.com [--invite K7Q2] [--name PC]`. It shows the ID and
// the password, asks "Allow?" on the console when somebody wants to see the screen (y or n), and understands "new" (a new password) and
// "revoke" (take control back: the viewer only watches from then on) and "quit". QuickDesk's window (step 6) does the same with buttons; this is the same DeskHost.
public sealed class DeskConsole(TextReader input, TextWriter output)
{
    private readonly object _gate = new();
    private TaskCompletionSource<bool>? _question;

    // Returns when cancelled (0), or when the server turns the host away (1).
    public async Task<int> RunAsync(Uri server, string? invite, string name, string version, CancellationToken cancellationToken, Func<string>? newPassword = null, Func<Uri, string?>? pcKey = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var options = new DeskHostOptions
        {
            Server = server,
            Invite = invite,
            Name = name,
            Version = version,
            Confirm = AskAsync,
            Log = text => WriteLine("  (" + text + ")"),
            NewPassword = newPassword,
            PcKeyProvider = pcKey,
            // The console names an anonymous connection as one (ANONYMOUS CONNECTION in the question and the status line, with the time left).
            AllowAnonymous = true,
        };
        var host = new DeskHost(options);
        host.Notice += notice => WriteLine("  " + Describe(notice));
        var shown = "";
        host.Changed += () =>
        {
            var text = Describe(host);
            lock (_gate)
            {
                if (text == shown)
                {
                    return;
                }

                shown = text;
            }

            WriteLine(text);
        };

        WriteLine($"Desk host for {server.Host}. Type \"new\" for a new password, \"revoke\" to take control back, \"quit\" to stop; answer a question with y or n.");
        var reading = Task.Run(() => ReadAsync(host, stop), CancellationToken.None);
        await host.RunAsync(stop.Token);
        stop.Cancel();
        _ = reading;
        return host.State == DeskState.Failed ? 1 : 0;
    }

    private static string Describe(DeskHost host) => host.State switch
    {
        DeskState.Online => host.DeskId is { } id
            ? $"Online.  ID: {DeskApi.FormatId(id)}{(host.IdIsFixed ? $" (this PC's ID, kept {host.IdKeptDays} days without use)" : host.FixedIdBusy ? " (this PC's fixed ID is busy - this ID is good for this start only)" : "")}   Password: {host.Password}" + (host.Viewer is { } viewer ? $"   ({(host.ViewerAnonymous ? Anonymous : viewer)} {ModeVerb(host.ViewerMode, host.HasSession)}{TimeLeft(host.SessionUntil)})" : "")
            : "Online.",
        DeskState.Reconnecting => "Connection lost - trying again (the ID stays for two minutes).",
        DeskState.Failed => "The server will not have this host: " + Reason(host.Problem),
        DeskState.Stopped => "Stopped.",
        _ => "Asking the server for an ID ...",
    };

    // What a viewer did with the clipboard, the sound or files, in a line for the person at the console.
    private static string Describe(DeskNotice notice) => notice.Kind switch
    {
        DeskNoticeKind.ClipboardFromViewer => $"The viewer put {(notice.Detail == "image" ? "a picture" : "text")} on this machine's clipboard.",
        DeskNoticeKind.ClipboardToViewer => $"This machine's clipboard ({(notice.Detail == "image" ? "a picture" : "text")}) went to the viewer.",
        DeskNoticeKind.FileIncoming => $"The viewer sends {(notice.Count == 1 ? "the file " + notice.Detail : notice.Count + " files")} ({notice.Size} bytes) to the Downloads folder.",
        DeskNoticeKind.FileReceived => $"File saved: {notice.Path}",
        DeskNoticeKind.FileRefused => $"A file transfer did not work ({notice.Detail}).",
        DeskNoticeKind.SoundStarted => "The viewer listens to this machine's sound.",
        DeskNoticeKind.SoundStopped => "The viewer stopped listening.",
        _ => notice.Kind.ToString(),
    };

    // Step 13: a viewer without an account is never shown by a name of its own.
    private const string Anonymous = "ANONYMOUS CONNECTION:";

    private static string TimeLeft(DateTimeOffset? until) => until is { } end
        ? $", ends by itself at {end.ToLocalTime():HH:mm:ss} ({Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalMinutes))} min left)"
        : "";

    private static string ModeVerb(string? mode, bool watching) => (mode, watching) switch
    {
        (DeskModes.View, true) => "is watching",
        (DeskModes.View, false) => "asks to watch",
        (_, true) => "is controlling",
        _ => "asks to control",
    };

    private static string Reason(string? problem) => problem switch
    {
        "quickdesk_off" => "QuickDesk is switched off on this server.",
        "invite_required" => "this server wants an invitation (--invite).",
        "invite_unknown" => "the invitation is unknown or has run out.",
        _ => problem ?? "refused.",
    };

    // The question to the person at the machine, answered by the next line of input.
    private async Task<bool> AskAsync(DeskRequest request)
    {
        var question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _question = question;
        }

        var wants = request.Kind == DeskRequestKind.ControlRequest
            ? "wants to control this PC now (so far only watching)"
            : request.Mode == DeskModes.View ? "wants to look at this screen (watch only)" : "wants to control this PC";
        var who = request.Anonymous ? $"{Anonymous} somebody without an account" : request.Viewer;
        var limit = request.Limit is { } most ? $" (it ends by itself after {Math.Ceiling(most.TotalMinutes)} minutes)" : "";
        WriteLine($"{who} from {request.Server} {wants}" + (request.Invited ? " (with the invitation of this program)" : "") + limit + ". Allow? [y/N]");
        using var withdrawn = request.Cancelled.Register(() =>
        {
            WriteLine("  The question is withdrawn.");
            question.TrySetResult(false);
        });
        try
        {
            return await question.Task;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_question, question))
                {
                    _question = null;
                }
            }
        }
    }

    private async Task ReadAsync(DeskHost host, CancellationTokenSource stop)
    {
        while (!stop.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (line is null)
            {
                // No console to ask: a question is a no, the host goes on.
                lock (_gate)
                {
                    _question?.TrySetResult(false);
                }

                return;
            }

            var word = line.Trim().ToLowerInvariant();
            TaskCompletionSource<bool>? question;
            lock (_gate)
            {
                question = _question;
            }

            if (question is not null)
            {
                question.TrySetResult(word is "y" or "yes" or "j" or "ja");
            }
            else if (word == "new")
            {
                host.NewPassword();
            }
            else if (word == "revoke")
            {
                _ = host.RevokeControlAsync();
            }
            else if (word is "quit" or "q" or "exit")
            {
                stop.Cancel();
            }
        }
    }

    private void WriteLine(string text)
    {
        lock (output)
        {
            output.WriteLine(text);
            output.Flush();
        }
    }
}
