namespace AchievementTracker.App;

/// <summary>
/// The themed dialog's queue (code review UIX-07, easy item 45, 15 November 2026). A dialog
/// asked for while another is open used to be handed the FIRST dialog's answer without ever
/// being shown: a background notice was silently dropped, and a confirm arriving behind a
/// notice would have been "confirmed" by the notice's OK. Each request now waits its turn and
/// gets its own answer. Window-free, so a check can drive it.
/// </summary>
internal sealed class DialogQueue
{
    private readonly Queue<(AppDialog Dialog, TaskCompletionSource<bool> Answer)> _waiting = new();
    private (AppDialog Dialog, TaskCompletionSource<bool> Answer)? _open;

    /// <summary>The dialog on screen, or null.</summary>
    internal AppDialog? Open => _open?.Dialog;

    /// <summary>
    /// Asks a question. <paramref name="showNow"/> is true when nothing is open, and the caller
    /// shows <paramref name="dialog"/> at once; otherwise it waits behind the open one.
    /// </summary>
    internal Task<bool> Request(AppDialog dialog, out bool showNow)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_open is null)
        {
            _open = (dialog, answer);
            showNow = true;
        }
        else
        {
            _waiting.Enqueue((dialog, answer));
            showNow = false;
        }
        return answer.Task;
    }

    /// <summary>
    /// Answers the open dialog and returns the next one to show, or null when none waits.
    /// Does nothing (and returns null) when nothing is open.
    /// </summary>
    internal AppDialog? Answer(bool answer)
    {
        if (_open is not { } current) return null;
        _open = _waiting.Count > 0 ? _waiting.Dequeue() : null;
        current.Answer.TrySetResult(answer);
        return _open?.Dialog;
    }
}
