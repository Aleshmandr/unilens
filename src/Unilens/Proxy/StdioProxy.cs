using System.IO.Pipelines;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Unilens.Daemon;
using Unilens.Instances;
using Unilens.Projects;

namespace Unilens.Proxy;

/// <summary>
/// Copies newline-delimited JSON-RPC messages between this process's standard streams and what it serves: the daemon of
/// a Unity project over its socket, or the in-process <see cref="FallbackServer"/> when it serves no project. It remembers
/// the client's <c>initialize</c> request, <c>initialized</c> notification and open <c>subscriptions/listen</c> request;
/// when the daemon goes away it fails the requests that daemon had received, connects to a new daemon, replays those
/// messages (dropping the replayed answers the client already has) and continues, so the MCP client keeps its server. It
/// follows the session's folder the same way (<see cref="SessionRoots"/>): when the session moves into another Unity
/// project, the proxy moves to that project's daemon.
/// </summary>
internal sealed class StdioProxy
{
    private const int MaxReconnectAttempts = 3;

    /// <summary>
    /// How long the proxy waits for the first daemon before it serves the fallback instead: well inside the 30 seconds
    /// Claude Code waits for a server to start, since a server that does not answer in time is skipped like one that
    /// failed (see <see cref="FallbackServer"/>). Starting a daemon and stopping an older one may take longer.
    /// </summary>
    internal static readonly TimeSpan FirstConnectTimeout = TimeSpan.FromSeconds(20);

    private const string ResendMessage = "The Unilens daemon stopped while handling this request; send it again.";

    private const string MayHaveWrittenMessage =
        "The Unilens daemon stopped while handling this request, so its result was lost. The change may already have been " +
        "written: check the files (for example with git diff) before running it again.";

    private const string ProjectChangedNote = "The session moved into another folder, and Unilens now serves the Unity project there:\n";

    private const string ProjectReachedNote = "Unilens has now started for the session's Unity project, and its tools are available:\n";

    private const string UnreadableCallMessage =
        "Unilens could not read this tool call: its arguments hold text that is not valid Unicode or a name twice. Send it " +
        "again with valid arguments.";

    // The proxy and the daemon are one executable, so the daemon's tool attributes say which tools never change files.
    private static readonly Lazy<HashSet<string>> SafeToResendTools = new(FindSafeToResendTools);

    // A result with a note keeps non-ASCII text as it came; escaping it would only make the line longer.
    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Func<DaemonIdentity, DaemonClient> _createClient;
    private readonly Stream _stdout;
    private readonly SemaphoreSlim _stdoutLock = new(1, 1);
    // Held while the connection is opened or replaced: at the start, after a lost daemon, and to serve another project.
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly Lock _stateLock = new();
    // Each request in flight with the connection it was written to: only that connection's daemon can answer it.
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);

    // Written under _connectionLock.
    private Connection? _connection;
    private ProxyTarget _served;

    // Only the loop that reads the client's messages uses these.
    private string _sessionFolder;
    // The daemon of the session's project while it is not the one served, because it could not be reached yet.
    private ProxyTarget? _desired;
    // Whether the desired project is the one found at the start, whose daemon was not reached then.
    private bool _desiredAtStart;
    private string _desiredProblem = string.Empty;
    private long _desiredRetryAt;

    // Under _stateLock.
    private string? _initializeLine;
    private string? _initializeId;
    private bool _initializeAnswered;
    private string? _initializedLine;
    private string? _listenLine;
    private string? _listenId;
    private bool _listenAcknowledged;
    private bool _listenToolsChanged;
    private bool _closing;
    // The project the client's server instructions name: the one served first, or none when that was the fallback.
    private string? _instructedProjectId;
    private string? _projectChangedNote;
    private string? _projectChangedNoteId;
    private string? _folderNote;

    /// <param name="start">What to serve first: the daemon of the project found at the start, or the fallback.</param>
    /// <param name="sessionFolder">The folder the session started in, from which <paramref name="start"/> was found.</param>
    /// <param name="createClient">The client of the daemon of a project the session moves into.</param>
    /// <param name="stdout">The client's side.</param>
    public StdioProxy(ProxyTarget start, string sessionFolder, Func<DaemonIdentity, DaemonClient> createClient, Stream stdout)
    {
        _served = start;
        _sessionFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionFolder));
        _createClient = createClient;
        _stdout = stdout;
        _instructedProjectId = start.ProjectId;
    }

    /// <summary>How long a daemon that could not be reached is left alone before a tool call tries it again.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a move to the daemon of another project may wait for it.</summary>
    internal TimeSpan MoveTimeout { get; init; } = FirstConnectTimeout;

    /// <summary>The time in milliseconds that <see cref="RetryDelay"/> is measured in (tests set it).</summary>
    internal Func<long> Clock { get; init; } = static () => Environment.TickCount64;

    public async Task<int> RunAsync(Stream stdin, CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        using StreamReader reader = new(stdin, new UTF8Encoding(false));
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                MessageInfo message = Inspect(line);
                Track(line, message);
                if (message.Method == "tools/call" && message.Id is { } id)
                {
                    if (message.Roots == RootsUse.Ask)
                    {
                        // The client sends the call again, with a new id, carrying its roots.
                        await WriteToClientAsync(SessionRoots.InputRequired(id), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (message.Roots == RootsUse.Answer)
                    {
                        if (SessionRoots.TakeAnswer(line, out string? firstRoot) is not { } call)
                        {
                            string text = JsonSerializer.Serialize(UnreadableCallMessage);
                            await WriteToClientAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32602,\"message\":" + text + "}}", cancellationToken)
                                .ConfigureAwait(false);
                            continue;
                        }

                        line = call;
                        FollowSessionFolder(SessionRoots.ToFolder(firstRoot));
                    }

                    if (!await ServeSessionProjectAsync(id, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                }

                if (!await SendAsync(line, message, cancellationToken).ConfigureAwait(false))
                {
                    return 1;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client closed the proxy.
        }

        lock (_stateLock)
        {
            _closing = true;
        }

        _connection?.Dispose();
        return 0;
    }

    /// <summary>
    /// Connects to the first project's daemon, or starts the fallback. A daemon not reached within
    /// <see cref="FirstConnectTimeout"/> leaves the fallback in its place, and a later tool call tries it again.
    /// </summary>
    private async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_served.Client is { } client && !await ConnectAsync(FirstConnectTimeout, cancellationToken).ConfigureAwait(false))
        {
            await ReportUnreachableAsync(client).ConfigureAwait(false);
            _desired = _served;
            _desiredAtStart = true;
            _desiredRetryAt = Clock() + (long)RetryDelay.TotalMilliseconds;
            lock (_stateLock)
            {
                _instructedProjectId = null;
            }

            _served = ProxyTarget.ForFallback(
                _desiredProblem,
                $"Unilens could not start for the Unity project at {client.Identity.ProjectRoot} (log: {client.Paths.LogFile(client.Identity.Id)}), " +
                    "so its tools are unavailable for now: use grep and Read for C#.");
        }

        if (_served.Client is null)
        {
            await ConnectAsync(timeout: null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes the session's folder from the client's roots: the project there becomes the one to serve. A folder outside a
    /// Unity project, or above several, changes nothing but a note, or the fallback's status.
    /// </summary>
    private void FollowSessionFolder(string? folder)
    {
        if (folder is null || PathComparer.Instance.Equals(folder, _sessionFolder))
        {
            return;
        }

        _sessionFolder = folder;
        ProjectDiscovery discovery;
        DaemonIdentity? identity = null;
        try
        {
            discovery = ProjectRootLocator.Discover(folder);
            if (discovery.Root is { } root)
            {
                identity = DaemonIdentity.Create(root);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return;
        }

        if (identity is not null)
        {
            lock (_stateLock)
            {
                _folderNote = null;
            }
        }
        else
        {
            _desired = null;
            if (_served.Client is null)
            {
                _served.Status = FallbackServer.DescribeMissingProject(discovery);
                return;
            }

            lock (_stateLock)
            {
                _folderNote = $"The session's folder is now {folder}, which is not in one Unity project, so Unilens still serves the " +
                    $"Unity project at {_served.ProjectRoot}: its tools answer for that project.";
            }

            return;
        }

        if (identity.Id == _served.ProjectId)
        {
            _desired = null;
        }
        else if (identity.Id != _desired?.ProjectId)
        {
            _desired = ProxyTarget.ForDaemon(_createClient(identity));
            _desiredAtStart = false;
            _desiredRetryAt = 0;
        }
    }

    /// <summary>
    /// Before a tool call, serves the project of the session's folder when that is another one. Returns <c>false</c> when
    /// the call was answered here instead: its daemon cannot be reached, and the call must not go to another project.
    /// </summary>
    private async Task<bool> ServeSessionProjectAsync(string id, CancellationToken cancellationToken)
    {
        if (_desired is not { Client: { } client } desired)
        {
            return true;
        }

        if (Clock() >= _desiredRetryAt)
        {
            if (await MoveToAsync(desired, sessionMoved: !_desiredAtStart, cancellationToken).ConfigureAwait(false))
            {
                _desired = null;
                return true;
            }

            _desiredRetryAt = Clock() + (long)RetryDelay.TotalMilliseconds;
            await ReportUnreachableAsync(client).ConfigureAwait(false);
        }

        if (_served.Client is null)
        {
            // The fallback answers with the reason.
            _served.Status = _desiredProblem;
            return true;
        }

        string text = JsonSerializer.Serialize(_desiredProblem);
        await WriteToClientAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + text + "}],\"isError\":true,\"resultType\":\"complete\"}}",
                cancellationToken)
            .ConfigureAwait(false);
        return false;
    }

    private async Task ReportUnreachableAsync(DaemonClient client)
    {
        string root = client.Identity.ProjectRoot;
        string log = client.Paths.LogFile(client.Identity.Id);
        string? problem = client.Paths.FindProblem();
        await Console.Error.WriteLineAsync($"unilens: cannot start or reach the daemon for {root} (log: {log}){(problem is null ? null : ". " + problem)}").ConfigureAwait(false);
        _desiredProblem = $"Unilens could not start or reach its daemon for the Unity project at {root}, so it serves nothing there " +
            $"(daemon log: {log}).{(problem is null ? null : " " + problem)} It tries again at a tool call {RetryDelay.TotalSeconds:0} " +
            "seconds after the last try; until then use grep and Read for C# there. Reconnecting the unilens server (/mcp in " +
            "Claude Code) also tries again.";
    }

    private void Track(string line, MessageInfo message)
    {
        lock (_stateLock)
        {
            if (message.Method == "initialize")
            {
                _initializeLine = line;
                _initializeId = message.Id;
                _initializeAnswered = false;
            }
            else if (message.Method == "notifications/initialized")
            {
                _initializedLine = line;
            }
            else if (message.Method == "subscriptions/listen" && message.Id is not null)
            {
                // MCP 2026-07-28: the client holds this request open for the server's notifications as long as it is
                // connected. Every daemon the proxy connects to gets it.
                _listenLine = line;
                _listenId = message.Id;
                _listenAcknowledged = false;
                _listenToolsChanged = WantsToolListChanges(line);
            }
        }
    }

    private async Task<bool> SendAsync(string line, MessageInfo message, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        string? requestId = message.Method is not null ? message.Id : null;
        for (int attempt = 0; attempt <= MaxReconnectAttempts; attempt++)
        {
            await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            Connection? connection = _connection;
            _connectionLock.Release();
            if (connection is not null)
            {
                if (connection.HasReplayed(line))
                {
                    // The reconnect already sent the remembered message to this daemon.
                    return true;
                }

                bool open;
                lock (_stateLock)
                {
                    // A connection that ended may still take a write without an error, and its requests have been failed.
                    open = !connection.Closed;
                    if (open && requestId is not null)
                    {
                        // Before the write: a fast daemon may answer before the write returns.
                        _pending[requestId] = new PendingRequest(connection, message.MayChangeFiles, IsToolCall: message.Method == "tools/call");
                    }
                }

                if (open)
                {
                    try
                    {
                        await connection.Output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                        await connection.Output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        return true;
                    }
                    catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
                    {
                        // The line did not reach the daemon, which went away: send it to the next daemon, unless a
                        // reconnect has already answered it with an error. Never both.
                        if (requestId is not null && !TryTakeBack(requestId, connection))
                        {
                            return true;
                        }
                    }
                }
            }

            if (!await ReconnectAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Removes a request from the pending ones if it is still pending on <paramref name="connection"/>.</summary>
    private bool TryTakeBack(string requestId, Connection connection)
    {
        lock (_stateLock)
        {
            if (_pending.TryGetValue(requestId, out PendingRequest? pending) && ReferenceEquals(pending.Connection, connection))
            {
                _pending.Remove(requestId);
                return true;
            }

            return false;
        }
    }

    private async Task<bool> ReconnectAsync(Connection? broken, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (broken is not null)
            {
                lock (_stateLock)
                {
                    broken.Closed = true;
                }

                await FailPendingAsync(broken, cancellationToken).ConfigureAwait(false);
            }

            if (_connection is not null && !ReferenceEquals(_connection, broken))
            {
                return true;
            }

            _connection?.Dispose();
            _connection = null;
            for (int attempt = 0; attempt < MaxReconnectAttempts; attempt++)
            {
                if (await OpenAsync(_served, replay: true, timeout: null, cancellationToken).ConfigureAwait(false) is { } connection)
                {
                    _connection = connection;
                    return true;
                }
            }

            await Console.Error.WriteLineAsync("unilens: lost the daemon and could not start a new one").ConfigureAwait(false);
            return false;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task<bool> ConnectAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await OpenAsync(_served, replay: false, timeout, cancellationToken).ConfigureAwait(false) is not { } connection)
            {
                return false;
            }

            _connection = connection;
            return true;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>
    /// Serves <paramref name="target"/> instead of what is served: connects to it and replays the remembered messages,
    /// then fails the requests the old connection still had (as when its daemon goes away) and closes it. The client is
    /// told that the tools changed, and the next tool result carries the new project's instructions, with what happened:
    /// the session moved into the project, or (<paramref name="sessionMoved"/> unset) the daemon of the project the
    /// session started in was reached at last. Returns <c>false</c>, and changes nothing, when the target's daemon cannot
    /// be reached.
    /// </summary>
    private async Task<bool> MoveToAsync(ProxyTarget target, bool sessionMoved, CancellationToken cancellationToken)
    {
        await _connectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await OpenAsync(target, replay: true, MoveTimeout, cancellationToken).ConfigureAwait(false) is not { } connection)
            {
                return false;
            }

            Connection? old = _connection;
            _connection = connection;
            _served = target;
            if (old is not null)
            {
                lock (_stateLock)
                {
                    old.Closed = true;
                }

                await FailPendingAsync(old, cancellationToken).ConfigureAwait(false);
                old.Dispose();
            }

            string? root = target.ProjectRoot;
            string? instructions = root is null ? null : ProjectInstructions.For(root);
            lock (_stateLock)
            {
                _folderNote = null;
                _projectChangedNote = instructions is null ? null : (sessionMoved ? ProjectChangedNote : ProjectReachedNote) + instructions;
                _projectChangedNoteId = target.ProjectId;
            }

            await Console.Error.WriteLineAsync(
                    sessionMoved
                        ? $"unilens: the session moved to {_sessionFolder}; serving the Unity project at {root}"
                        : $"unilens: reached the daemon for {root}; serving it")
                .ConfigureAwait(false);
            await NotifyToolsChangedAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>
    /// A connection to <paramref name="target"/> with the remembered client messages written to it when
    /// <paramref name="replay"/> is set, and its pump running; <c>null</c> when its daemon could not be reached, also
    /// when <paramref name="timeout"/> ran out.
    /// </summary>
    private async Task<Connection?> OpenAsync(ProxyTarget target, bool replay, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        Connection connection;
        if (target.Client is { } client)
        {
            NetworkStream? stream = await ConnectOrStartAsync(client, timeout, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            connection = new Connection(target, stream, stream, close: null);
        }
        else
        {
            connection = StartFallback(target);
        }

        List<string> replayed = [];
        PendingRequest? listenBefore = null;
        lock (_stateLock)
        {
            if (replay && _initializeLine is not null)
            {
                replayed.Add(_initializeLine);
                if (_initializedLine is not null)
                {
                    replayed.Add(_initializedLine);
                }

                if (_initializeAnswered)
                {
                    connection.DropResponseId = _initializeId;
                }
                else if (_initializeId is not null)
                {
                    // The client still waits for this answer (its daemon went away first): the new daemon gives it.
                    _pending[_initializeId] = new PendingRequest(connection, MayChangeFiles: false, IsToolCall: false);
                }
            }

            if (replay && _listenLine is not null && _listenId is not null)
            {
                // The client keeps waiting on its subscription, which this server holds from now on. The client already
                // has its acknowledgement, unless the old server never sent one.
                replayed.Add(_listenLine);
                _pending.TryGetValue(_listenId, out listenBefore);
                _pending[_listenId] = new PendingRequest(connection, MayChangeFiles: false, IsToolCall: false);
                connection.DropAcknowledgement = _listenAcknowledged;
            }

            connection.Replayed = replayed;
        }

        try
        {
            foreach (string line in replayed)
            {
                await connection.Output.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancellationToken).ConfigureAwait(false);
            }

            await connection.Output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            lock (_stateLock)
            {
                if (_initializeId is not null && _pending.TryGetValue(_initializeId, out PendingRequest? pending) && ReferenceEquals(pending.Connection, connection))
                {
                    _pending.Remove(_initializeId);
                }

                if (_listenId is not null && _pending.TryGetValue(_listenId, out PendingRequest? listen) && ReferenceEquals(listen.Connection, connection))
                {
                    // Back to the connection that holds it, when a move to another project failed.
                    if (listenBefore is not null)
                    {
                        _pending[_listenId] = listenBefore;
                    }
                    else
                    {
                        _pending.Remove(_listenId);
                    }
                }
            }

            connection.Dispose();
            return null;
        }

        connection.ReadTask = Task.Run(() => PumpAsync(connection, cancellationToken), CancellationToken.None);
        return connection;
    }

    /// <summary>A stream to a daemon, or <c>null</c> when none could be reached, also when <paramref name="timeout"/> ran out.</summary>
    private static async Task<NetworkStream?> ConnectOrStartAsync(DaemonClient client, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (timeout is not { } limit)
        {
            return await client.ConnectOrStartAsync(cancellationToken).ConfigureAwait(false);
        }

        using CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(limit);
        try
        {
            return await client.ConnectOrStartAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The fallback server, run in this process behind two in-memory pipes so that the proxy can leave it for a project's
    /// daemon. Its end reaches the pump as the end of a daemon's stream does; closing the connection ends its input.
    /// </summary>
    private static Connection StartFallback(ProxyTarget target)
    {
        Pipe toServer = new();
        Pipe fromServer = new();
        _ = Task.Run(async () =>
        {
            try
            {
                await FallbackServer.RunAsync(() => target.Status, target.Instructions, toServer.Reader.AsStream(), fromServer.Writer.AsStream(leaveOpen: true), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await Console.Error.WriteLineAsync($"unilens: the fallback server failed: {exception}").ConfigureAwait(false);
            }
            finally
            {
                await fromServer.Writer.CompleteAsync().ConfigureAwait(false);
            }
        });
        return new Connection(target, fromServer.Reader.AsStream(), toServer.Writer.AsStream(), close: () => toServer.Writer.Complete());
    }

    private async Task PumpAsync(Connection connection, CancellationToken cancellationToken)
    {
        try
        {
            using StreamReader reader = new(connection.Input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                MessageInfo message = Inspect(line);
                string text = line;
                if (message.Method is null && message.Id is { } id)
                {
                    if (TakeResponse(connection, id) is not { } pending)
                    {
                        continue;
                    }

                    if (pending.IsToolCall)
                    {
                        text = AddNotes(connection, line);
                    }
                }
                else if (message.Method == "notifications/subscriptions/acknowledged" && !PassAcknowledgement(connection))
                {
                    continue;
                }

                await WriteToClientAsync(text, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // Handled below like the end of the stream.
        }

        bool closing;
        lock (_stateLock)
        {
            connection.Closed = true;
            closing = _closing;
        }

        if (!closing && !cancellationToken.IsCancellationRequested)
        {
            await ReconnectAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a response from <paramref name="connection"/> goes to the client, and the request it answers: only the
    /// answer to a request this connection carries does. A request already failed because its daemon went away never gets
    /// a second answer, and the answer to a replayed <c>initialize</c> the client already has is dropped.
    /// </summary>
    private PendingRequest? TakeResponse(Connection connection, string id)
    {
        lock (_stateLock)
        {
            if (connection.DropResponseId is not null && id == connection.DropResponseId)
            {
                connection.DropResponseId = null;
                return null;
            }

            if (!_pending.TryGetValue(id, out PendingRequest? pending) || !ReferenceEquals(pending.Connection, connection))
            {
                return null;
            }

            _pending.Remove(id);
            if (id == _initializeId)
            {
                _initializeAnswered = true;
            }

            if (id == _listenId)
            {
                _listenLine = null;
                _listenId = null;
            }

            return pending;
        }
    }

    /// <summary>
    /// Whether a subscription's acknowledgement goes to the client: not the one a replayed subscription gets, nor one from
    /// a connection that no longer holds the subscription.
    /// </summary>
    private bool PassAcknowledgement(Connection connection)
    {
        lock (_stateLock)
        {
            if (connection.DropAcknowledgement)
            {
                connection.DropAcknowledgement = false;
                return false;
            }

            if (_listenId is not null && _pending.TryGetValue(_listenId, out PendingRequest? listen) && !ReferenceEquals(listen.Connection, connection))
            {
                return false;
            }

            _listenAcknowledged = true;
            return true;
        }
    }

    /// <summary>
    /// A tool result with notes for the agent put first, since Claude Code keeps the instructions of the server's first
    /// answer for the whole session: once, the instructions of the project the session moved into; then which project is
    /// served, as long as it is not the one those instructions name; and once, that the session's folder has no project.
    /// </summary>
    private string AddNotes(Connection connection, string line)
    {
        if (connection.Target.ProjectRoot is not { } root)
        {
            return line;
        }

        lock (_stateLock)
        {
            if (!(_projectChangedNote is not null && _projectChangedNoteId == connection.Target.ProjectId)
                && connection.Target.ProjectId == _instructedProjectId
                && !(_folderNote is not null && ReferenceEquals(connection, _connection)))
            {
                return line;
            }
        }

        JsonArray content;
        JsonObject response;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject parsed || parsed["result"] is not JsonObject result || result["content"] is not JsonArray items)
            {
                return line;
            }

            response = parsed;
            content = items;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return line;
        }

        List<string> notes = [];
        lock (_stateLock)
        {
            if (_projectChangedNote is not null && _projectChangedNoteId == connection.Target.ProjectId)
            {
                notes.Add(_projectChangedNote);
                _projectChangedNote = null;
            }
            else if (connection.Target.ProjectId != _instructedProjectId)
            {
                notes.Add($"Unilens serves the Unity project at {root}; tool paths are relative to it.");
            }

            if (_folderNote is not null && ReferenceEquals(connection, _connection))
            {
                notes.Add(_folderNote);
                _folderNote = null;
            }
        }

        if (notes.Count == 0)
        {
            return line;
        }

        content.Insert(0, new JsonObject { ["type"] = "text", ["text"] = string.Join("\n\n", notes) });
        return response.ToJsonString(WriteOptions);
    }

    /// <summary>
    /// Tells the client that the tools may have changed, as a server does: after the initialize handshake plainly, and on
    /// MCP 2026-07-28 through the client's subscription when it asked for these notifications.
    /// </summary>
    private async Task NotifyToolsChangedAsync(CancellationToken cancellationToken)
    {
        string? line;
        lock (_stateLock)
        {
            line = _initializeLine is not null
                ? "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\"}"
                : _listenId is not null && _listenToolsChanged
                    ? "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/tools/list_changed\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/subscriptionId\":" + _listenId + "}}}"
                    : null;
        }

        if (line is not null)
        {
            await WriteToClientAsync(line, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Answers with an error every request written to <paramref name="broken"/>, whose daemon went away or which the proxy
    /// left for another project. The client's <c>initialize</c> and its subscription are left out: the next connection
    /// gets them replayed and answers them.
    /// </summary>
    private async Task FailPendingAsync(Connection broken, CancellationToken cancellationToken)
    {
        List<(string Id, bool MayChangeFiles)> failed = [];
        lock (_stateLock)
        {
            foreach ((string id, PendingRequest pending) in _pending)
            {
                if (ReferenceEquals(pending.Connection, broken))
                {
                    failed.Add((id, pending.MayChangeFiles));
                }
            }

            foreach ((string id, bool _) in failed)
            {
                _pending.Remove(id);
            }

            failed.RemoveAll(request => request.Id == _initializeId || request.Id == _listenId);
        }

        foreach ((string id, bool mayChangeFiles) in failed)
        {
            string message = JsonSerializer.Serialize(mayChangeFiles ? MayHaveWrittenMessage : ResendMessage);
            await WriteToClientAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"error\":{\"code\":-32603,\"message\":" + message + "}}", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task WriteToClientAsync(string line, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _stdoutLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stdout.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stdout.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stdoutLock.Release();
        }
    }

    /// <summary>
    /// The method and the JSON id of a message (either may be <c>null</c>), whether it is a tool call that may change
    /// files (a call of a tool that writes, without <c>preview: true</c>), and what to do about the session's folder.
    /// </summary>
    internal static MessageInfo Inspect(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            string? method = root.TryGetProperty("method", out JsonElement methodElement) ? JsonRpcText.StringOf(methodElement) : null;
            string? id = root.TryGetProperty("id", out JsonElement idElement) && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? JsonRpcText.IdOf(idElement)
                : null;
            bool toolCall = method == "tools/call";
            RootsUse roots = toolCall && root.TryGetProperty("params", out JsonElement parameters) ? SessionRoots.Classify(parameters) : RootsUse.None;
            return new MessageInfo(method, id, toolCall && MayChangeFiles(root)) { Roots = roots };
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static bool MayChangeFiles(JsonElement request)
    {
        if (!request.TryGetProperty("params", out JsonElement parameters) || parameters.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (parameters.TryGetProperty("name", out JsonElement name) && JsonRpcText.StringOf(name) is { } toolName && SafeToResendTools.Value.Contains(toolName))
        {
            return false;
        }

        // A preview reports what it would change and writes nothing.
        return !(parameters.TryGetProperty("arguments", out JsonElement arguments)
            && arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("preview", out JsonElement preview)
            && preview.ValueKind == JsonValueKind.True);
    }

    /// <summary>Whether a <c>subscriptions/listen</c> request asks for <c>notifications/tools/list_changed</c>.</summary>
    private static bool WantsToolListChanges(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.TryGetProperty("params", out JsonElement parameters)
                && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("notifications", out JsonElement notifications)
                && notifications.ValueKind == JsonValueKind.Object
                && notifications.TryGetProperty("toolsListChanged", out JsonElement tools)
                && tools.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The tools that never change files: read-only or not destructive, as their attributes say.</summary>
    private static HashSet<string> FindSafeToResendTools()
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (Type type in typeof(StdioProxy).Assembly.GetTypes().Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null))
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } toolName } attribute && (attribute.ReadOnly || !attribute.Destructive))
                {
                    names.Add(toolName);
                }
            }
        }

        return names;
    }

    /// <summary>What the proxy needs to know of a JSON-RPC message.</summary>
    internal readonly record struct MessageInfo(string? Method, string? Id, bool MayChangeFiles)
    {
        /// <summary>For a <c>tools/call</c>: what to do about the session's folder.</summary>
        public RootsUse Roots { get; init; }
    }

    private sealed record PendingRequest(Connection Connection, bool MayChangeFiles, bool IsToolCall);

    /// <summary>
    /// What the proxy reads from and writes to: a daemon's socket, or the in-process fallback's pipes. Its state is
    /// guarded by the proxy's state lock.
    /// </summary>
    private sealed class Connection(ProxyTarget target, Stream input, Stream output, Action? close) : IDisposable
    {
        public ProxyTarget Target { get; } = target;

        public Stream Input { get; } = input;

        public Stream Output { get; } = output;

        /// <summary>The answer to drop: to a replayed <c>initialize</c> the client already has an answer to.</summary>
        public string? DropResponseId { get; set; }

        /// <summary>Whether to drop the acknowledgement of the replayed subscription, which the client already has.</summary>
        public bool DropAcknowledgement { get; set; }

        /// <summary>Whether the connection ended, or the proxy left it: nothing more is written to it.</summary>
        public bool Closed { get; set; }

        /// <summary>The remembered client messages the reconnect sent to this daemon.</summary>
        public IReadOnlyList<string> Replayed { get; set; } = [];

        public Task? ReadTask { get; set; }

        public bool HasReplayed(string line) => Replayed.Any(replayed => ReferenceEquals(replayed, line));

        public void Dispose()
        {
            if (close is not null)
            {
                close();
            }
            else
            {
                Output.Dispose();
            }
        }
    }
}
