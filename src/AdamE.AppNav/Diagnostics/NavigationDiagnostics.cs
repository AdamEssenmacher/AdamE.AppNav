using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AdamE.AppNav.Diagnostics;

/// <summary>
/// Emits navigation diagnostics to observers, an optional logger, and the current
/// <see cref="Activity"/>.
/// </summary>
/// <remarks>
/// A diagnostics instance is intentionally lightweight and can be shared by router services.
/// Events are delivered synchronously to observers after they are mirrored to logging and
/// tracing. Observer failures do not interrupt navigation; they are converted into
/// <see cref="NavigationDiagnosticEventKind.DiagnosticObserverFailed"/> events.
/// </remarks>
public sealed class NavigationDiagnostics
{
    /// <summary>
    /// Gets a disabled diagnostics instance that ignores subscribers, observers, and write calls.
    /// </summary>
    public static NavigationDiagnostics None { get; } = new(false, null, null, null);

    private readonly Lock _gate = new();
    private readonly List<INavigationDiagnosticObserver> _observers = [];
    private readonly bool _enabled;
    private readonly ILogger? _logger;
    private readonly NavigationDiagnosticDataMode _dataMode;
    private readonly INavigationDiagnosticRedactor? _redactor;
    private EventHandler<NavigationDiagnosticEvent>? _eventWritten;

    /// <summary>
    /// Initializes a diagnostics instance that emits events and optionally mirrors them to a logger.
    /// </summary>
    /// <param name="logger">The logger that should receive diagnostic events, or <see langword="null"/> to skip logging.</param>
    /// <param name="options">Options controlling how diagnostic data is exposed.</param>
    /// <param name="redactor">An optional application-specific redactor.</param>
    public NavigationDiagnostics(
        ILogger? logger = null,
        NavigationDiagnosticsOptions? options = null,
        INavigationDiagnosticRedactor? redactor = null)
        : this(true, logger, options, redactor)
    {
    }

    private NavigationDiagnostics(
        bool enabled,
        ILogger? logger,
        NavigationDiagnosticsOptions? options,
        INavigationDiagnosticRedactor? redactor)
    {
        _enabled = enabled;
        _logger = logger;
        _dataMode = options?.DataMode ?? NavigationDiagnosticDataMode.Safe;
        _redactor = redactor;
    }

    /// <summary>
    /// Occurs when a navigation diagnostic event is written.
    /// </summary>
    /// <remarks>
    /// Handlers are invoked synchronously. Exceptions thrown by handlers are isolated from
    /// navigation and reported as diagnostic observer failures.
    /// </remarks>
    public event EventHandler<NavigationDiagnosticEvent>? EventWritten
    {
        add
        {
            if (!_enabled || value is null)
                return;

            lock (_gate)
            {
                _eventWritten += value;
            }
        }

        remove
        {
            if (!_enabled || value is null)
                return;

            lock (_gate)
            {
                _eventWritten -= value;
            }
        }
    }

    /// <summary>
    /// Adds an observer that will receive later navigation diagnostic events.
    /// </summary>
    /// <param name="observer">The observer to notify when events are written.</param>
    /// <remarks>
    /// Observers are retained for the lifetime of this diagnostics instance. Use
    /// <see cref="EventWritten"/> instead when subscription removal is required.
    /// </remarks>
    public void AddObserver(INavigationDiagnosticObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        if (!_enabled) return;

        lock (_gate)
        {
            _observers.Add(observer);
        }
    }

    /// <summary>
    /// Writes a navigation diagnostic event.
    /// </summary>
    /// <param name="kind">The event kind that identifies what happened.</param>
    /// <param name="operationId">The correlation identifier for the navigation operation.</param>
    /// <param name="message">A human-readable message for logs and diagnostics.</param>
    /// <param name="data">Optional structured metadata for the event.</param>
    /// <param name="severity">An explicit severity, or <see langword="null"/> to infer one from <paramref name="kind"/>.</param>
    /// <param name="phase">An explicit phase, or <see langword="null"/> to infer one from <paramref name="kind"/>.</param>
    public void Write(
        NavigationDiagnosticEventKind kind,
        string operationId,
        string message,
        IReadOnlyDictionary<string, object?>? data = null,
        LogLevel? severity = null,
        NavigationDiagnosticPhase? phase = null)
    {
        WriteWithException(kind, operationId, message, data, exception: null, severity, phase);
    }

    /// <summary>
    /// Writes a navigation diagnostic event, creating its structured data only when the event may be consumed.
    /// </summary>
    /// <typeparam name="TState">The type of state passed to the data factory.</typeparam>
    /// <param name="kind">The event kind that identifies what happened.</param>
    /// <param name="operationId">The correlation identifier for the navigation operation.</param>
    /// <param name="message">A human-readable message for logs and diagnostics.</param>
    /// <param name="state">The state needed to create the structured data.</param>
    /// <param name="createData">The factory that creates the structured data, or returns <see langword="null"/> for no data.</param>
    /// <param name="severity">An explicit severity, or <see langword="null"/> to infer one from <paramref name="kind"/>.</param>
    /// <param name="phase">An explicit phase, or <see langword="null"/> to infer one from <paramref name="kind"/>.</param>
    public void WriteLazy<TState>(
        NavigationDiagnosticEventKind kind,
        string operationId,
        string message,
        TState state,
        Func<TState, IReadOnlyDictionary<string, object?>?> createData,
        LogLevel? severity = null,
        NavigationDiagnosticPhase? phase = null)
    {
        ArgumentNullException.ThrowIfNull(createData);

        WriteLazy(kind, operationId, (message, state, createData),
            static payload => (payload.message, payload.createData(payload.state)), severity, phase);
    }

    /// <summary>
    /// Writes a navigation diagnostic event and optionally supplies its exception to the logger.
    /// </summary>
    /// <remarks>
    /// The logger receives the exception only in <see cref="NavigationDiagnosticDataMode.Full"/> mode
    /// without a custom redactor. The exception argument is separate from the structured event data.
    /// </remarks>
    /// <param name="kind">The event kind that identifies what happened.</param>
    /// <param name="operationId">The correlation identifier for the navigation operation.</param>
    /// <param name="message">A human-readable message for logs and diagnostics.</param>
    /// <param name="data">Structured metadata for the event, or <see langword="null"/>.</param>
    /// <param name="exception">The original exception, or <see langword="null"/>.</param>
    /// <param name="severity">An explicit severity, or <see langword="null"/> to infer one from <paramref name="kind"/>.</param>
    /// <param name="phase">An explicit phase, or <see langword="null"/> to infer one from <paramref name="kind"/>.</param>
    public void WriteWithException(
        NavigationDiagnosticEventKind kind,
        string operationId,
        string message,
        IReadOnlyDictionary<string, object?>? data,
        Exception? exception,
        LogLevel? severity = null,
        NavigationDiagnosticPhase? phase = null)
    {
        WriteLazy(kind, operationId, (message, data), static payload => payload, severity, phase, exception);
    }

    // Pass state to a static factory so a skipped event needs no payload or closure.
    internal void WriteLazy<TState>(
        NavigationDiagnosticEventKind kind,
        string operationId,
        TState state,
        Func<TState, (string Message, IReadOnlyDictionary<string, object?>? Data)?> createPayload,
        LogLevel? severity = null,
        NavigationDiagnosticPhase? phase = null,
        Exception? exception = null)
    {
        if (!_enabled)
            return;

        bool hasActivity = Activity.Current is not null;
        EventHandler<NavigationDiagnosticEvent>? eventWritten;
        INavigationDiagnosticObserver[] observers;
        lock (_gate)
        {
            eventWritten = _eventWritten;
            observers = _observers.Count == 0 ? [] : _observers.ToArray();
        }

        if (_redactor is null && _logger is null && !hasActivity && eventWritten is null && observers.Length == 0)
            return;

        LogLevel effectiveSeverity = severity ?? InferSeverity(kind);
        bool hasLogger;
        try
        {
            hasLogger = _logger?.IsEnabled(effectiveSeverity) == true;
        }
        catch
        {
            hasLogger = false;
        }

        if (_redactor is null && !hasLogger && !hasActivity && eventWritten is null && observers.Length == 0)
            return;

        if (createPayload(state) is not { } payload)
            return;

        var rawEvent = new NavigationDiagnosticEvent(
            kind,
            operationId,
            payload.Message,
            DateTimeOffset.UtcNow,
            payload.Data ?? EmptyData.Value,
            effectiveSeverity,
            phase ?? InferPhase(kind));
        NavigationDiagnosticEvent diagnosticEvent = PrepareEvent(rawEvent);

        TryMirrorToLogger(diagnosticEvent, exception);
        TryMirrorToActivity(diagnosticEvent);

        // Observer callbacks must never become part of the navigation control flow.
        if (eventWritten is not null)
            foreach (Delegate handler in eventWritten.GetInvocationList())
            {
                if (handler is not EventHandler<NavigationDiagnosticEvent> eventHandler)
                    continue;

                try
                {
                    eventHandler(this, diagnosticEvent);
                }
                catch (Exception ex)
                {
                    WriteObserverFailure(kind, operationId, ex);
                }
            }

        foreach (INavigationDiagnosticObserver observer in observers)
            try
            {
                observer.OnNavigationDiagnosticEvent(diagnosticEvent);
            }
            catch (Exception ex)
            {
                WriteObserverFailure(kind, operationId, ex);
            }
    }

    // Observer failure events are mirrored to logger/activity and event handlers only. Sending
    // them to INavigationDiagnosticObserver instances could recursively call the observer that just failed.
    private void WriteObserverFailure(
        NavigationDiagnosticEventKind originalKind,
        string operationId,
        Exception exception)
    {
        var rawFailureEvent = new NavigationDiagnosticEvent(
            NavigationDiagnosticEventKind.DiagnosticObserverFailed,
            operationId,
            $"A navigation diagnostic observer failed while handling '{originalKind}'.",
            DateTimeOffset.UtcNow,
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.OriginalKind] = originalKind.ToString(),
                [NavigationDiagnosticDataKeys.ExceptionType] = exception.GetType().FullName,
                [NavigationDiagnosticDataKeys.ExceptionMessage] = exception.Message
            },
            LogLevel.Error,
            NavigationDiagnosticPhase.Diagnostics);
        NavigationDiagnosticEvent failureEvent = PrepareEvent(rawFailureEvent);

        TryMirrorToLogger(failureEvent, exception);
        TryMirrorToActivity(failureEvent);

        EventHandler<NavigationDiagnosticEvent>? eventWritten;
        lock (_gate)
        {
            eventWritten = _eventWritten;
        }

        if (eventWritten is null)
            return;

        foreach (Delegate handler in eventWritten.GetInvocationList())
        {
            if (handler is not EventHandler<NavigationDiagnosticEvent> eventHandler)
                continue;

            try
            {
                eventHandler(this, failureEvent);
            }
            catch
            {
                // Diagnostic observers are intentionally isolated from navigation.
            }
        }
    }

    private NavigationDiagnosticEvent PrepareEvent(NavigationDiagnosticEvent rawEvent)
    {
        if (_dataMode == NavigationDiagnosticDataMode.Full && _redactor is null)
            return rawEvent;

        NavigationDiagnosticEvent builtInSafe;
        try
        {
            builtInSafe = NavigationDiagnosticSanitizer.Sanitize(rawEvent);
        }
        catch
        {
            builtInSafe = rawEvent with
            {
                Message = $"Navigation diagnostic: {rawEvent.Kind}.",
                Data = EmptyData.Value
            };
        }

        NavigationDiagnosticEvent redactorInput = _dataMode == NavigationDiagnosticDataMode.Full
            ? rawEvent
            : builtInSafe;

        if (_redactor is null)
            return redactorInput;

        try
        {
            NavigationDiagnosticEvent? redacted = _redactor.Redact(redactorInput);
            return redacted is null || redacted.OperationId is null || redacted.Message is null || redacted.Data is null
                ? builtInSafe
                : redacted;
        }
        catch
        {
            return builtInSafe;
        }
    }

    private void TryMirrorToLogger(NavigationDiagnosticEvent diagnosticEvent, Exception? exception)
    {
        try
        {
            MirrorToLogger(diagnosticEvent, exception);
        }
        catch
        {
            // Logging providers are external observers and cannot participate in navigation control flow.
        }
    }

    private static void TryMirrorToActivity(NavigationDiagnosticEvent diagnosticEvent)
    {
        try
        {
            MirrorToActivity(diagnosticEvent);
        }
        catch
        {
            // Tracing providers are external observers and cannot participate in navigation control flow.
        }
    }

    private void MirrorToLogger(NavigationDiagnosticEvent diagnosticEvent, Exception? exception)
    {
        if (_logger is null || !_logger.IsEnabled(diagnosticEvent.Severity))
            return;

        _logger.Log(
            diagnosticEvent.Severity,
            _dataMode == NavigationDiagnosticDataMode.Full && _redactor is null ? exception : null,
            "Navigation {Kind} ({Phase}) operation {OperationId}: {Message} {@Data}",
            diagnosticEvent.Kind,
            diagnosticEvent.Phase,
            diagnosticEvent.OperationId,
            diagnosticEvent.Message,
            diagnosticEvent.Data);
    }

    // Activity tags keep the latest value queryable on Activity.Current, while ActivityEvent tags
    // preserve the values that belonged to this specific diagnostic event.
    private static void MirrorToActivity(NavigationDiagnosticEvent diagnosticEvent)
    {
        Activity? activity = Activity.Current;
        if (activity is null)
            return;

        var tags = new ActivityTagsCollection
        {
            ["navigation.kind"] = diagnosticEvent.Kind.ToString(),
            ["navigation.phase"] = diagnosticEvent.Phase.ToString(),
            ["navigation.severity"] = diagnosticEvent.Severity.ToString(),
            ["navigation.message"] = diagnosticEvent.Message
        };

        foreach (KeyValuePair<string, object?> pair in diagnosticEvent.Data)
        {
            string tagName = ToActivityTagName(pair.Key);
            tags[tagName] = pair.Value;
            activity.SetTag(tagName, pair.Value);
        }

        activity.AddEvent(new ActivityEvent(
            diagnosticEvent.Kind.ToString(),
            diagnosticEvent.Timestamp,
            tags));
    }

    private static string ToActivityTagName(string dataKey)
    {
        return dataKey switch
        {
            NavigationDiagnosticDataKeys.RouteType => "navigation.route_type",
            NavigationDiagnosticDataKeys.RouteTemplate => "navigation.route_template",
            NavigationDiagnosticDataKeys.RequestSource => "navigation.source",
            NavigationDiagnosticDataKeys.RequestDisposition => "navigation.disposition",
            NavigationDiagnosticDataKeys.ProvenanceProvider => "navigation.provenance.provider",
            NavigationDiagnosticDataKeys.ProvenanceOriginalUri => "navigation.provenance.original_uri",
            NavigationDiagnosticDataKeys.ProvenanceReferrerUri => "navigation.provenance.referrer_uri",
            NavigationDiagnosticDataKeys.ProvenanceCorrelationId => "navigation.provenance.correlation_id",
            NavigationDiagnosticDataKeys.ProvenanceIsColdStart => "navigation.provenance.is_cold_start",
            NavigationDiagnosticDataKeys.ProvenanceAttributes => "navigation.provenance.attributes",
            NavigationDiagnosticDataKeys.PlanKind => "navigation.plan_kind",
            NavigationDiagnosticDataKeys.Platform => "navigation.platform",
            NavigationDiagnosticDataKeys.ExceptionType => "navigation.exception_type",
            NavigationDiagnosticDataKeys.ExceptionMessage => "navigation.exception_message",
            _ => $"navigation.{dataKey}"
        };
    }

    private static LogLevel InferSeverity(NavigationDiagnosticEventKind kind)
    {
        string? name = Enum.GetName(kind);
        return name?.EndsWith("Failed", StringComparison.Ordinal) == true ||
               kind is NavigationDiagnosticEventKind.NavigationFailed or
                   NavigationDiagnosticEventKind.RequestRedirectLoopDetected or
                   NavigationDiagnosticEventKind.DiagnosticObserverFailed or
                   NavigationDiagnosticEventKind.EntryLeaseDefectReported
            ? LogLevel.Error
            : kind is NavigationDiagnosticEventKind.RouteNotMatched or
                    NavigationDiagnosticEventKind.BackUnhandled or
                    NavigationDiagnosticEventKind.ReconciliationRejected or
                    NavigationDiagnosticEventKind.EntryLeaseNotInPlan or
                    NavigationDiagnosticEventKind.EntryLeaseShutdownWaiting or
                    NavigationDiagnosticEventKind.DeferredRequestStoreQuarantined or
                    NavigationDiagnosticEventKind.DeferredRequestStoreOverflowed
                ? LogLevel.Warning
                : kind is NavigationDiagnosticEventKind.PresentationPageCreated or
                    NavigationDiagnosticEventKind.PresentationPageReleased or
                    NavigationDiagnosticEventKind.PresentationHandlerAttached or
                    NavigationDiagnosticEventKind.PresentationHandlerDetached
                    ? LogLevel.Debug
                    : name?.EndsWith("Started", StringComparison.Ordinal) == true
                        ? LogLevel.Debug
                        : LogLevel.Information;
    }

    private static NavigationDiagnosticPhase InferPhase(NavigationDiagnosticEventKind kind)
    {
        return kind switch
        {
            NavigationDiagnosticEventKind.RouteMatchingStarted or
                NavigationDiagnosticEventKind.RouteMatched or
                NavigationDiagnosticEventKind.RouteNotMatched or
                NavigationDiagnosticEventKind.RouteFallbackSelected or
                NavigationDiagnosticEventKind.RouteMatchingFailed =>
                NavigationDiagnosticPhase.RouteMatching,
            NavigationDiagnosticEventKind.RequestPolicyStarted or
                NavigationDiagnosticEventKind.RequestRedirected or
                NavigationDiagnosticEventKind.RequestRedirectLoopDetected or
                NavigationDiagnosticEventKind.RequestPolicyCompleted or
                NavigationDiagnosticEventKind.RequestPolicyFailed =>
                NavigationDiagnosticPhase.RequestPolicy,
            NavigationDiagnosticEventKind.PlanningStarted or
                NavigationDiagnosticEventKind.PlanningCompleted or
                NavigationDiagnosticEventKind.PlanningFailed or
                NavigationDiagnosticEventKind.EntryLeaseNotInPlan =>
                NavigationDiagnosticPhase.Planning,
            NavigationDiagnosticEventKind.RequestTransformStarted or
                NavigationDiagnosticEventKind.RequestTransformCompleted or
                NavigationDiagnosticEventKind.RequestTransformFailed =>
                NavigationDiagnosticPhase.RequestTransformation,
            NavigationDiagnosticEventKind.PresentationStarted or
                NavigationDiagnosticEventKind.PresentationPageCreated or
                NavigationDiagnosticEventKind.PresentationPageReleased or
                NavigationDiagnosticEventKind.PresentationHandlerAttached or
                NavigationDiagnosticEventKind.PresentationHandlerDetached or
                NavigationDiagnosticEventKind.PresentationPresenterDisposed or
                NavigationDiagnosticEventKind.PresentationVerificationFailed or
                NavigationDiagnosticEventKind.PresentationRollbackStarted or
                NavigationDiagnosticEventKind.PresentationRollbackCompleted or
                NavigationDiagnosticEventKind.PresentationRollbackFailed or
                NavigationDiagnosticEventKind.PresentationPageReleaseFailed or
                NavigationDiagnosticEventKind.EntryLeaseDefectReported or
                NavigationDiagnosticEventKind.EntryLeaseReleaseFailed or
                NavigationDiagnosticEventKind.EntryLeaseShutdownWaiting or
                NavigationDiagnosticEventKind.PresentationCompleted or
                NavigationDiagnosticEventKind.PresentationSettlementFailed or
                NavigationDiagnosticEventKind.PresentationFailed =>
                NavigationDiagnosticPhase.Presentation,
            NavigationDiagnosticEventKind.DeferredRequestStoreQuarantined or
                NavigationDiagnosticEventKind.DeferredRequestStoreReset or
                NavigationDiagnosticEventKind.DeferredRequestStorePruned or
                NavigationDiagnosticEventKind.DeferredRequestStoreOverflowed =>
                NavigationDiagnosticPhase.Persistence,
            NavigationDiagnosticEventKind.StartupStarted or
                NavigationDiagnosticEventKind.StartupAppLinkPending or
                NavigationDiagnosticEventKind.StartupDeferredRequestPending or
                NavigationDiagnosticEventKind.StartupFallbackNavigated or
                NavigationDiagnosticEventKind.StartupCompleted or
                NavigationDiagnosticEventKind.StartupFailed =>
                NavigationDiagnosticPhase.Startup,
            NavigationDiagnosticEventKind.ReconciliationStarted or
                NavigationDiagnosticEventKind.ReconciliationCompleted or
                NavigationDiagnosticEventKind.ReconciliationFailed or
                NavigationDiagnosticEventKind.ReconciliationRejected =>
                NavigationDiagnosticPhase.Reconciliation,
            NavigationDiagnosticEventKind.BackStarted or
                NavigationDiagnosticEventKind.BackEvaluated or
                NavigationDiagnosticEventKind.BackPolicyStarted or
                NavigationDiagnosticEventKind.BackPolicyCompleted or
                NavigationDiagnosticEventKind.BackPolicyFailed or
                NavigationDiagnosticEventKind.BackCanceled or
                NavigationDiagnosticEventKind.BackCompleted or
                NavigationDiagnosticEventKind.BackUnhandled or
                NavigationDiagnosticEventKind.BackFailed =>
                NavigationDiagnosticPhase.Back,
            NavigationDiagnosticEventKind.AppLinkReceived or
                NavigationDiagnosticEventKind.AppLinkBuffered or
                NavigationDiagnosticEventKind.AppLinkDispatched or
                NavigationDiagnosticEventKind.AppLinkFailed or
                NavigationDiagnosticEventKind.ExternalNavigationRejected or
                NavigationDiagnosticEventKind.ExternalNavigationRetrying or
                NavigationDiagnosticEventKind.ExternalNavigationExpired or
                NavigationDiagnosticEventKind.ExternalNavigationOverflowed or
                NavigationDiagnosticEventKind.ExternalNavigationDeduplicated or
                NavigationDiagnosticEventKind.ExternalNavigationTerminalDrop =>
                NavigationDiagnosticPhase.AppLink,
            NavigationDiagnosticEventKind.DiagnosticObserverFailed =>
                NavigationDiagnosticPhase.Diagnostics,
            _ => NavigationDiagnosticPhase.Navigation
        };
    }

    private static class EmptyData
    {
        public static readonly IReadOnlyDictionary<string, object?> Value = new Dictionary<string, object?>();
    }
}
