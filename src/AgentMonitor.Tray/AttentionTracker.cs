using AgentMonitor.Core.Sessions;
using AgentMonitor.Core.Status;

namespace AgentMonitor.Tray;

/// <summary>
/// Turns a set of sessions into a tray colour by how much they want you:
/// <list type="bullet">
///   <item><b>Red</b> — at least one session is blocked partway through a turn, waiting
///   for an approval or an answer, and you haven't looked yet ("stuck on you").</item>
///   <item><b>Green</b> — at least one session became ready recently and you
///   haven't looked yet ("needs you now").</item>
///   <item><b>Amber</b> — something is working, nothing fresh waiting.</item>
///   <item><b>Grey</b> — nothing wants you (idle, already-seen, or not running).</item>
/// </list>
/// A waiting session stops counting as "fresh" once you look at it (its window
/// shares the foreground lineage and hosts no other session), when it resumes/dies,
/// or after a timeout. A blocked session doesn't time out, because it can't get any
/// further until you do something.
///
/// Sessions are evaluated in the background but acknowledged from the UI, so the two take
/// turns.
/// </summary>
internal sealed class AttentionTracker
{
    // A file that's locked for a moment can hide a session, or its status, for a poll or
    // two. Forgetting it straight away would ping you again when it came back.
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromSeconds(5);

    // A session you've seen can drop off the list for a while, such as a blocked one past the
    // aggregator's cutoff while blocked sessions are shown as finished. It shouldn't come
    // back as news if nothing's happened since.
    private static readonly TimeSpan RememberSeenFor = TimeSpan.FromDays(1);

    private readonly object _lock = new();
    private readonly TimeSpan _freshWindow;
    private readonly Dictionary<string, WaitingSession> _waiting = new();
    private DateTimeOffset _lastEvaluated;
    private bool? _separatedBlocked;

    // The last process map, and the foreground and session processes it was made for.
    private Dictionary<int, int>? _parents;
    private int[] _parentsFor = Array.Empty<int>();

    /// <summary>What we remember about a session that's waiting for you.</summary>
    private sealed class WaitingSession
    {
        /// <summary>When it was last evaluated as waiting.</summary>
        public DateTimeOffset LastWaiting { get; set; }

        /// <summary>Its LastActivity at that point.</summary>
        public DateTimeOffset? LastActivity { get; set; }

        /// <summary>Its status at that point, which is AwaitingInput or Blocked.</summary>
        public SessionStatus Status { get; set; }

        public bool IsSeen { get; set; }

        /// <summary>The LastActivity you've seen, which is null if the session doesn't report one.</summary>
        public DateTimeOffset? SeenActivity { get; set; }

        /// <summary>True if it's been in <see cref="NewlyReady"/> since it started needing you.</summary>
        public bool IsAnnounced { get; set; }
    }

    public AttentionTracker(TimeSpan? freshWindow = null)
    {
        _freshWindow = freshWindow ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// The sessions that started needing you in the last <see cref="Evaluate"/>. Each is only
    /// here once, rather than every time it's evaluated while it keeps waiting.
    /// </summary>
    public IReadOnlyList<AgentSession> NewlyReady { get; private set; } = Array.Empty<AgentSession>();

    /// <summary>Works out the tray colour, and which sessions need you.</summary>
    /// <param name="sessions">Every session in the latest snapshot</param>
    /// <param name="now">The current time</param>
    /// <param name="foregroundPid">Gets the foreground window's process</param>
    /// <param name="parentMap">Gets every process's parent</param>
    /// <param name="separatesBlocked">Whether the snapshot kept blocked sessions apart from finished ones</param>
    /// <returns>The colour, and the sessions that need you</returns>
    public (TrayColor Color, IReadOnlyList<AgentSession> NeedsYou) Evaluate(
        IReadOnlyList<AgentSession> sessions,
        DateTimeOffset now,
        Func<int?> foregroundPid,
        Func<Dictionary<int, int>> parentMap,
        bool separatesBlocked = true)
    {
        lock (_lock) return EvaluateLocked(sessions, now, foregroundPid, parentMap, separatesBlocked);
    }

    private (TrayColor Color, IReadOnlyList<AgentSession> NeedsYou) EvaluateLocked(
        IReadOnlyList<AgentSession> sessions,
        DateTimeOffset now,
        Func<int?> foregroundPid,
        Func<Dictionary<int, int>> parentMap,
        bool separatesBlocked)
    {
        var awaiting = sessions.Where(s => s.Status.IsWaiting()).ToList();

        // Turning the setting on or off moves sessions between blocked and finished, and in
        // and out of date, which isn't news.
        bool settingChanged = _separatedBlocked is bool separated && separated != separatesBlocked;
        _separatedBlocked = separatesBlocked;

        foreach (var session in awaiting)
        {
            // If it's back from a gap with newer activity, it's finished again since. Going
            // between blocked and finished without being seen to work is news too, even if
            // you'd seen it before.
            var waiting = Remember(session);
            bool wasAway = waiting.LastWaiting != _lastEvaluated;
            if (wasAway && session.LastActivity > waiting.LastActivity) waiting.IsAnnounced = false;
            if (waiting.LastWaiting != default && session.Status != waiting.Status && !settingChanged)
            {
                waiting.IsAnnounced = false;
                waiting.IsSeen = false;
            }

            waiting.LastWaiting = now;
            waiting.LastActivity = session.LastActivity;
            waiting.Status = session.Status;
        }

        _lastEvaluated = now;

        // Forget sessions that have gone back to work or been gone for a while, so a later
        // finish is treated as a brand-new ping. One you've seen only pings again if it has
        // newer activity, so it's kept for longer.
        var working = sessions.Where(s => s.Status == SessionStatus.Working).Select(Key).ToHashSet();
        foreach (var (key, waiting) in _waiting)
        {
            var keepFor = waiting.IsSeen ? RememberSeenFor : ForgetAfter;
            if (working.Contains(key) || now - waiting.LastWaiting > keepFor) _waiting.Remove(key);
        }

        // Only inspect the foreground when there's something a glance could clear.
        bool anyCandidate = awaiting.Any(s => IsFreshAndUnseen(s, now));
        int? fg = anyCandidate ? foregroundPid() : null;
        Dictionary<int, int>? parents = fg is int focused ? ParentsFor(focused, sessions, parentMap) : null;

        // Focus only counts as "I looked at this one" when the focused window
        // uniquely identifies a session. If it hosts several (Claude Desktop with
        // multiple tabs, or a multi-tab terminal), we can't tell which tab you're
        // on, so we don't acknowledge by focus — a background finish still pings.
        bool focusIsPrecise = fg is int fgPid && parents is not null
            && sessions.Count(s => s.ProcessId is int p
                && ForegroundWindow.ShareLineage(p, fgPid, parents)) == 1;

        var needsYou = new List<AgentSession>();
        var newlyReady = new List<AgentSession>();
        foreach (var session in awaiting)
        {
            if (focusIsPrecise && fg is int focusPid && session.ProcessId is int sessionPid
                && parents is not null
                && ForegroundWindow.ShareLineage(sessionPid, focusPid, parents))
            {
                Acknowledge(session); // you're looking at this specific session
            }

            bool isReady = IsFreshAndUnseen(session, now);
            var waiting = Remember(session);
            if (isReady) needsYou.Add(session);
            if (isReady && !waiting.IsAnnounced && !settingChanged) newlyReady.Add(session);
            waiting.IsAnnounced = isReady;
        }

        NewlyReady = newlyReady;

        var color = needsYou.Any(s => s.Status == SessionStatus.Blocked)
            ? TrayColor.Red
            : needsYou.Count > 0
                ? TrayColor.Green
                : sessions.Any(s => s.Status == SessionStatus.Working)
                    ? TrayColor.Amber
                    : TrayColor.Grey;

        return (color, needsYou);
    }

    /// <summary>Marks a waiting session as seen, until it next finishes or needs you.</summary>
    public void Acknowledge(AgentSession session)
    {
        lock (_lock)
        {
            var waiting = Remember(session);
            waiting.IsSeen = true;
            waiting.SeenActivity = session.LastActivity;
            waiting.IsAnnounced = false; // so the next finish pings
        }
    }

    /// <summary>
    /// Gets the process map, making a new one only if the processes we're asking about have
    /// changed. A process keeps the same parent, and making the map means listing them all.
    /// </summary>
    private Dictionary<int, int> ParentsFor(
        int foreground, IReadOnlyList<AgentSession> sessions, Func<Dictionary<int, int>> parentMap)
    {
        var pids = sessions.Select(s => s.ProcessId).OfType<int>().Order().Prepend(foreground).ToArray();

        // An empty map means the processes couldn't be listed, so try again.
        if (_parents is not { Count: > 0 } || !pids.SequenceEqual(_parentsFor))
        {
            _parents = parentMap();
            _parentsFor = pids;
        }

        return _parents;
    }

    private WaitingSession Remember(AgentSession session)
    {
        if (!_waiting.TryGetValue(Key(session), out var waiting))
        {
            waiting = new WaitingSession();
            _waiting.Add(Key(session), waiting);
        }

        return waiting;
    }

    private bool IsFreshAndUnseen(AgentSession session, DateTimeOffset now)
    {
        var since = session.LastActivity ?? now;
        bool fresh = session.Status == SessionStatus.Blocked || now - since < _freshWindow;
        bool seen = _waiting.TryGetValue(Key(session), out var waiting) && waiting.IsSeen
            && (session.LastActivity is null
                ? waiting.SeenActivity is null
                : waiting.SeenActivity >= session.LastActivity);
        return fresh && !seen;
    }

    private static string Key(AgentSession s) => $"{s.ProviderId}/{s.SessionId}";
}
