using AdamE.AppNav.Diagnostics;
using AdamE.AppNav.Navigation;
using AdamE.AppNav.Plans;
using AdamE.AppNav.Policies;
using AdamE.AppNav.Presentation;
using AdamE.AppNav.Requests;
using AdamE.AppNav.Routing;
using AdamE.AppNav.State;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace AdamE.AppNav.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public async Task NavigatorEmitsPipelineDiagnostics()
    {
        var diagnostics = new NavigationDiagnostics();
        var events = new List<NavigationDiagnosticEventKind>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent.Kind);

        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        var incomingUri = new Uri("https://example.com/stores/northwind/products/123?variant=blue&promo=spring");
        await navigator.NavigateAsync(RouterNavigationRequest.FromUri(
            incomingUri,
            NavigationRequestSource.Test,
            provenance: new NavigationRequestProvenance(
                provider: "branch",
                originalUri: incomingUri,
                referrerUri: new Uri("https://referrer.example/invite"),
                correlationId: "correlation-1",
                isColdStart: true)));

        Assert.Contains(NavigationDiagnosticEventKind.RouteMatchingStarted, events);
        Assert.Contains(NavigationDiagnosticEventKind.RouteMatched, events);
        Assert.Contains(NavigationDiagnosticEventKind.PlanningStarted, events);
        Assert.Contains(NavigationDiagnosticEventKind.PlanningCompleted, events);
        Assert.Contains(NavigationDiagnosticEventKind.PresentationStarted, events);
        Assert.Contains(NavigationDiagnosticEventKind.PresentationCompleted, events);
    }

    [Fact]
    public async Task NavigatorEmitsStructuredDiagnostics()
    {
        var diagnostics = new NavigationDiagnostics();
        var events = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);

        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        var incomingUri = new Uri("https://example.com/stores/northwind/products/123?variant=blue&promo=spring");
        await navigator.NavigateAsync(RouterNavigationRequest.FromUri(
            incomingUri,
            NavigationRequestSource.Test,
            provenance: new NavigationRequestProvenance(
                provider: "branch",
                originalUri: incomingUri,
                referrerUri: new Uri("https://referrer.example/invite"),
                correlationId: "correlation-1",
                isColdStart: true,
                attributes: new Dictionary<string, string?>
                {
                    ["campaign"] = "spring",
                    ["nullable"] = null
                })));

        Assert.All(events, diagnosticEvent =>
        {
            Assert.False(string.IsNullOrWhiteSpace(diagnosticEvent.OperationId));
            Assert.True(Enum.IsDefined(diagnosticEvent.Severity));
            Assert.True(Enum.IsDefined(diagnosticEvent.Phase));
        });

        var routeMatched = Assert.Single(events, diagnosticEvent => diagnosticEvent.Kind == NavigationDiagnosticEventKind.RouteMatched);
        Assert.Equal(NavigationDiagnosticPhase.RouteMatching, routeMatched.Phase);
        Assert.Equal(LogLevel.Information, routeMatched.Severity);
        Assert.Equal("/stores/{storeId}/products/{productId:int}", routeMatched.Data[NavigationDiagnosticDataKeys.RouteTemplate]);
        Assert.DoesNotContain(routeMatched.Data.Keys, static key =>
            key.StartsWith("provenance", StringComparison.Ordinal));
        Assert.True(routeMatched.Data.ContainsKey(NavigationDiagnosticDataKeys.DurationMs));
    }

    [Fact]
    public async Task NavigatorEmitsTimedDiagnosticsToHandlerAddedDuringPlanning()
    {
        var diagnostics = new NavigationDiagnostics();
        var events = new List<NavigationDiagnosticEvent>();
        var planningStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuePlanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        var innerPlanner = new TestPlanner();

        var planner = new TestNavigationPlanner(async (context, cancellationToken) =>
        {
            planningStarted.SetResult();
            await continuePlanning.Task.WaitAsync(timeout, cancellationToken);
            return await innerPlanner.CreatePlanAsync(context, cancellationToken);
        });

        await using var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            planner,
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { Diagnostics = diagnostics });
        var request = RouterNavigationRequest.FromUri(
            new Uri("https://example.com/stores/northwind/products/123"),
            NavigationRequestSource.Test);

        long startedAt = Stopwatch.GetTimestamp();
        Task<NavigationResult> navigation = navigator.NavigateAsync(request).AsTask();
        await planningStarted.Task.WaitAsync(timeout);
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);
        continuePlanning.SetResult();
        await navigation.WaitAsync(timeout);

        Assert.Equal(
            [
                NavigationDiagnosticEventKind.PlanningCompleted,
                NavigationDiagnosticEventKind.PresentationStarted,
                NavigationDiagnosticEventKind.PresentationCompleted
            ],
            events.Select(static diagnosticEvent => diagnosticEvent.Kind));
        double duration = Assert.IsType<double>(events[0].Data[NavigationDiagnosticDataKeys.DurationMs]);
        Assert.InRange(duration, 0, Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
    }

    [Fact]
    public async Task NavigatorInvokesCustomRedactorWithoutOtherDiagnosticConsumers()
    {
        var redactor = new CapturingRedactor();
        var diagnostics = new NavigationDiagnostics(redactor: redactor);
        await using var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        await navigator.NavigateAsync(RouterNavigationRequest.FromUri(
            new Uri("https://example.com/stores/northwind/products/123"),
            NavigationRequestSource.Test));

        var diagnosticEvent = Assert.IsType<NavigationDiagnosticEvent>(redactor.Input);
        Assert.Equal(NavigationDiagnosticEventKind.PresentationCompleted, diagnosticEvent.Kind);
        Assert.IsType<double>(diagnosticEvent.Data[NavigationDiagnosticDataKeys.DurationMs]);
    }

    [Theory]
    [InlineData(NavigationDiagnosticEventKind.BackPolicyStarted, LogLevel.Debug, false)]
    [InlineData(NavigationDiagnosticEventKind.BackPolicyCompleted, LogLevel.Information, false)]
    [InlineData(NavigationDiagnosticEventKind.ReconciliationRejected, LogLevel.Warning, true)]
    [InlineData(NavigationDiagnosticEventKind.BackFailed, LogLevel.Error, true)]
    public void LazyWriteBuildsPayloadOnlyWhenLoggerEnablesEventLevel(
        NavigationDiagnosticEventKind kind,
        LogLevel severity,
        bool expected)
    {
        var logger = new CapturingLogger(LogLevel.Warning);
        var diagnostics = new NavigationDiagnostics(logger);
        int payloadsBuilt = 0;

        diagnostics.WriteLazy(kind, "operation", "message", message =>
        {
            payloadsBuilt++;
            return (message, null);
        });

        if (expected)
        {
            Assert.Equal(1, payloadsBuilt);
            Assert.Equal(severity, Assert.Single(logger.Entries).Level);
        }
        else
        {
            Assert.Equal(0, payloadsBuilt);
            Assert.Empty(logger.Entries);
        }
    }

    [Theory]
    [InlineData(LogLevel.Information, false)]
    [InlineData(LogLevel.Debug, true)]
    public void LazyLifecycleWriteBuildsDataOnlyWhenDebugLoggingIsEnabled(LogLevel minimumLevel, bool expected)
    {
        var logger = new CapturingLogger(minimumLevel);
        var diagnostics = new NavigationDiagnostics(logger);
        int payloadsBuilt = 0;

        diagnostics.WriteLazy(
            NavigationDiagnosticEventKind.PresentationHandlerAttached,
            "operation",
            "Modal dismissal handler was attached.",
            "Page.Disappearing",
            handlerName =>
            {
                payloadsBuilt++;
                return new Dictionary<string, object?> { [NavigationDiagnosticDataKeys.HandlerName] = handlerName };
            });

        if (expected)
        {
            Assert.Equal(1, payloadsBuilt);
            Assert.Equal(LogLevel.Debug, Assert.Single(logger.Entries).Level);
            Assert.Equal("Page.Disappearing", Assert.Single(logger.Data)[NavigationDiagnosticDataKeys.HandlerName]);
        }
        else
        {
            Assert.Equal(0, payloadsBuilt);
            Assert.Empty(logger.Entries);
        }
    }

    [Fact]
    public void LazyWriteDeliversToObserversWhenLoggerLevelCheckThrows()
    {
        var diagnostics = new NavigationDiagnostics(
            new ThrowingLogger(throwOnLevelCheck: true),
            new NavigationDiagnosticsOptions { DataMode = NavigationDiagnosticDataMode.Full });
        var observer = new CapturingObserver();
        diagnostics.AddObserver(observer);

        diagnostics.WriteLazy(NavigationDiagnosticEventKind.BackStarted, "operation", "main", static windowId =>
            ("Back started", new Dictionary<string, object?> { [NavigationDiagnosticDataKeys.WindowId] = windowId }));

        var diagnosticEvent = Assert.IsType<NavigationDiagnosticEvent>(observer.Event);
        Assert.Equal("main", diagnosticEvent.Data[NavigationDiagnosticDataKeys.WindowId]);
    }

    [Fact]
    public void SafeModeSanitizesBeforeObserversLoggersAndActivity()
    {
        var logger = new CapturingLogger();
        var diagnostics = new NavigationDiagnostics(logger);
        NavigationDiagnosticEvent? observed = null;
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;
        var observer = new CapturingObserver();
        diagnostics.AddObserver(observer);
        using var activity = new Activity("safe-diagnostics").Start();

        diagnostics.Write(
            NavigationDiagnosticEventKind.RouteMatchingFailed,
            "operation",
            "secret-message",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.Uri] = "https://user:password@example.com/path-secret?token=query-secret#fragment-secret",
                [NavigationDiagnosticDataKeys.Path] = "/path-secret",
                [NavigationDiagnosticDataKeys.ExceptionType] = typeof(InvalidOperationException).FullName,
                [NavigationDiagnosticDataKeys.ExceptionMessage] = "exception-secret",
                [NavigationDiagnosticDataKeys.RouteDiagnosticMessage] = "route-secret",
                [NavigationDiagnosticDataKeys.ProvenanceCorrelationId] = "correlation-secret",
                [NavigationDiagnosticDataKeys.ProvenanceOriginalUri] = "myapp:original-secret",
                [NavigationDiagnosticDataKeys.ProvenanceReferrerUri] = "https://referrer.example/referrer-secret",
                [NavigationDiagnosticDataKeys.ProvenanceAttributes] = new Dictionary<string, string?>
                {
                    ["campaign"] = "attribute-secret"
                },
                [NavigationDiagnosticDataKeys.RedirectFrom] =
                    "uri=https://example.com/redirect-secret?token=redirect-query-secret [Test, disposition=Auto, window=window-secret]",
                [NavigationDiagnosticDataKeys.RedirectTo] =
                    "route=SecretRoute:route-value-secret [Test, disposition=ReplaceCurrent, window=window-secret]",
                [NavigationDiagnosticDataKeys.RedirectTrace] =
                    "uri=/relative-secret [Test, disposition=Auto] -> route=SecretRoute:trace-secret [Test, disposition=ReplaceCurrent]",
                [NavigationDiagnosticDataKeys.WindowId] = "window-secret",
                [NavigationDiagnosticDataKeys.HostId] = "host-secret",
                [NavigationDiagnosticDataKeys.BranchId] = "branch-secret",
                [NavigationDiagnosticDataKeys.RouteEntryId] = "entry-secret",
                [NavigationDiagnosticDataKeys.PresentationOwnerRouteEntryId] = "owner-secret",
                [NavigationDiagnosticDataKeys.PresentationPageKey] = "page-key-secret",
                [NavigationDiagnosticDataKeys.ModalId] = "modal-secret",
                [NavigationDiagnosticDataKeys.PresentationPath] = "presentation-path-secret",
                [NavigationDiagnosticDataKeys.PresentationExpected] = "expected-secret",
                [NavigationDiagnosticDataKeys.PresentationActual] = "actual-secret"
            });

        Assert.NotNull(observed);
        Assert.Same(observed, observer.Event);
        Assert.Equal("https://example.com", observed!.Data[NavigationDiagnosticDataKeys.Uri]);
        Assert.Equal(
            "uri=https://example.com [Test, disposition=Auto]",
            observed.Data[NavigationDiagnosticDataKeys.RedirectFrom]);
        Assert.Equal(
            "route=SecretRoute [Test, disposition=ReplaceCurrent]",
            observed.Data[NavigationDiagnosticDataKeys.RedirectTo]);
        Assert.Equal(
            "uri=<relative-uri> [Test, disposition=Auto] -> route=SecretRoute [Test, disposition=ReplaceCurrent]",
            observed.Data[NavigationDiagnosticDataKeys.RedirectTrace]);
        Assert.False(observed.Data.ContainsKey(NavigationDiagnosticDataKeys.ExceptionMessage));
        Assert.False(observed.Data.ContainsKey(NavigationDiagnosticDataKeys.RouteDiagnosticMessage));
        Assert.False(observed.Data.ContainsKey(NavigationDiagnosticDataKeys.ProvenanceCorrelationId));
        foreach (string omittedKey in new[]
                 {
                     NavigationDiagnosticDataKeys.Path,
                     NavigationDiagnosticDataKeys.ProvenanceProvider,
                     NavigationDiagnosticDataKeys.ProvenanceOriginalUri,
                     NavigationDiagnosticDataKeys.ProvenanceReferrerUri,
                     NavigationDiagnosticDataKeys.ProvenanceCorrelationId,
                     NavigationDiagnosticDataKeys.ProvenanceIsColdStart,
                     NavigationDiagnosticDataKeys.ProvenanceAttributes,
                     NavigationDiagnosticDataKeys.WindowId,
                     NavigationDiagnosticDataKeys.HostId,
                     NavigationDiagnosticDataKeys.BranchId,
                     NavigationDiagnosticDataKeys.RouteEntryId,
                     NavigationDiagnosticDataKeys.PresentationOwnerRouteEntryId,
                     NavigationDiagnosticDataKeys.PresentationPageKey,
                     NavigationDiagnosticDataKeys.ModalId,
                     NavigationDiagnosticDataKeys.PresentationPath,
                     NavigationDiagnosticDataKeys.PresentationExpected,
                     NavigationDiagnosticDataKeys.PresentationActual
                 })
        {
            Assert.False(observed.Data.ContainsKey(omittedKey));
        }

        string emitted = string.Join("|", logger.Entries.Select(static entry => entry.Message)) +
                         string.Join("|", activity.TagObjects.Select(static tag => tag.Value?.ToString())) +
                         observed + observer.Event;
        foreach (string secret in new[]
                 {
                     "password", "path-secret", "query-secret", "fragment-secret", "exception-secret",
                     "route-secret", "correlation-secret", "attribute-secret", "secret-message",
                     "original-secret", "referrer-secret", "redirect-secret", "redirect-query-secret",
                     "route-value-secret", "relative-secret", "trace-secret", "window-secret", "host-secret",
                     "branch-secret", "entry-secret", "owner-secret", "page-key-secret", "modal-secret",
                     "presentation-path-secret", "expected-secret", "actual-secret"
                 })
        {
            Assert.DoesNotContain(secret, emitted, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, observed.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SafeModeSanitizesAdversarialRedirectTargetsAcrossEverySink()
    {
        RouterNavigationRequest redirectFrom = RouterNavigationRequest.FromRoute(
            new SensitiveRedirectRoute("a [b]", "from-secret"),
            NavigationRequestSource.AppLink,
            "from-window-secret, window=injected-from-secret",
            disposition: RouterNavigationDisposition.Contextual);
        RouterNavigationRequest redirectTo = RouterNavigationRequest.FromRoute(
            new SensitiveRedirectRoute("a [Push, disposition=Canonical]", "to-secret"),
            NavigationRequestSource.InAppCommand,
            "to-window-secret",
            disposition: RouterNavigationDisposition.ReplaceCurrent);
        RouterNavigationRequest traceTail = RouterNavigationRequest.FromUri(
            new Uri("https://user:password@example.org/trace-secret?token=trace-query-secret"),
            NavigationRequestSource.QrCode,
            "trace-window-secret, window=injected-trace-secret",
            disposition: RouterNavigationDisposition.Canonical);
        string rawFrom = RouterNavigationDiagnostics.DescribeRedirectTarget(redirectFrom);
        string rawTo = RouterNavigationDiagnostics.DescribeRedirectTarget(redirectTo);
        string rawTrace = RouterNavigationDiagnostics.BuildRedirectTrace(
            redirectFrom,
            [redirectTo, traceTail]);

        var logger = new CapturingLogger();
        var diagnostics = new NavigationDiagnostics(logger);
        NavigationDiagnosticEvent? observed = null;
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;
        var observer = new CapturingObserver();
        diagnostics.AddObserver(observer);
        using var activity = new Activity("adversarial-safe-redirects").Start();

        diagnostics.Write(
            NavigationDiagnosticEventKind.RequestRedirected,
            "operation",
            "redirect-message-secret",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.RedirectFrom] = rawFrom,
                [NavigationDiagnosticDataKeys.RedirectTo] = rawTo,
                [NavigationDiagnosticDataKeys.RedirectTrace] = rawTrace
            });

        Assert.NotNull(observed);
        Assert.Same(observed, observer.Event);
        Assert.Equal(
            "route=SensitiveRedirectRoute [AppLink, disposition=Contextual]",
            observed!.Data[NavigationDiagnosticDataKeys.RedirectFrom]);
        Assert.Equal(
            "route=SensitiveRedirectRoute [InAppCommand, disposition=ReplaceCurrent]",
            observed.Data[NavigationDiagnosticDataKeys.RedirectTo]);
        Assert.Equal(
            "route=SensitiveRedirectRoute [AppLink, disposition=Contextual] -> " +
            "route=SensitiveRedirectRoute [InAppCommand, disposition=ReplaceCurrent] -> " +
            "uri=https://example.org [QrCode, disposition=Canonical]",
            observed.Data[NavigationDiagnosticDataKeys.RedirectTrace]);

        IReadOnlyDictionary<string, object?> loggedData = Assert.Single(logger.Data);
        Assert.Equal(observed.Data, loggedData);
        Assert.Equal(
            observed.Data[NavigationDiagnosticDataKeys.RedirectFrom],
            activity.GetTagItem($"navigation.{NavigationDiagnosticDataKeys.RedirectFrom}"));
        Assert.Equal(
            observed.Data[NavigationDiagnosticDataKeys.RedirectTo],
            activity.GetTagItem($"navigation.{NavigationDiagnosticDataKeys.RedirectTo}"));
        Assert.Equal(
            observed.Data[NavigationDiagnosticDataKeys.RedirectTrace],
            activity.GetTagItem($"navigation.{NavigationDiagnosticDataKeys.RedirectTrace}"));

        string emitted = string.Join("|", logger.Entries.Select(static entry => entry.Message)) +
                         string.Join("|", loggedData.Select(static pair => $"{pair.Key}:{pair.Value}")) +
                         string.Join("|", activity.TagObjects.Select(static tag => $"{tag.Key}:{tag.Value}")) +
                         string.Join("|", activity.Events.SelectMany(static activityEvent =>
                             activityEvent.Tags.Select(tag => $"{tag.Key}:{tag.Value}"))) +
                         observed + observer.Event;
        foreach (string secret in new[]
                 {
                     "from-secret", "to-secret", "trace-secret", "trace-query-secret", "password",
                     "from-window-secret", "injected-from-secret", "to-window-secret", "trace-window-secret",
                     "injected-trace-secret", "redirect-message-secret", "Value = a [b]", "Token ="
                 })
        {
            Assert.DoesNotContain(secret, emitted, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(
        "route=SensitiveRedirectRoute:SensitiveRedirectRoute { Value = a [b], Token = secret } [UnknownSource, disposition=Auto]",
        "route=SensitiveRedirectRoute")]
    [InlineData(
        "route=SensitiveRedirectRoute:SensitiveRedirectRoute { Value = a [b], Token = secret } [Test, disposition=UnknownDisposition]",
        "route=SensitiveRedirectRoute")]
    [InlineData(
        "route=SensitiveRedirectRoute:SensitiveRedirectRoute { Value = a [b], Token = secret } [test, disposition=Auto]",
        "route=SensitiveRedirectRoute")]
    [InlineData(
        "route=SensitiveRedirectRoute:SensitiveRedirectRoute { Value = a [Test, disposition=Auto], Token = secret } [Push, disposition=Canonical, injected=secret]",
        "route=SensitiveRedirectRoute")]
    [InlineData(
        "uri=https://example.com/path-secret?token=secret [Test, disposition=1]",
        "uri=https://example.com")]
    [InlineData(
        "target-secret [Test, disposition=Auto]",
        "target=redacted")]
    public void SafeModeOmitsFakeOrMalformedRedirectEnvelopes(string rawTarget, string expected)
    {
        var diagnostics = new NavigationDiagnostics();
        NavigationDiagnosticEvent? observed = null;
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;

        diagnostics.Write(
            NavigationDiagnosticEventKind.RequestRedirected,
            "operation",
            "message",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.RedirectFrom] = rawTarget
            });

        Assert.NotNull(observed);
        string sanitized = Assert.IsType<string>(
            observed!.Data[NavigationDiagnosticDataKeys.RedirectFrom]);
        Assert.Equal(expected, sanitized);
        Assert.DoesNotContain("secret", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SafeModeReportsContextualFallbackStructurallyWithoutLeakingPlannerReason()
    {
        const string secret = "customer-4815162342";
        var diagnostics = new NavigationDiagnostics();
        var observed = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => observed.Add(diagnosticEvent);

        // A custom planner controls NavigationPlan.Reason, so it may carry anything the app puts
        // there. The structural fallback flag must be reported without the prose reaching Safe data.
        var planner = new TestNavigationPlanner((context, _) =>
            ValueTask.FromResult(new NavigationPlan(
                TestNavigationState.State(
                    "main",
                    TestNavigationState.Window(
                        "main",
                        TestNavigationState.Stack(
                            "stack",
                            TestNavigationState.Entry("route", context.Route)))),
                NavigationPlanKind.Navigate,
                $"rebuilt canonical topology for {secret}")
            {
                ContextualFallback = true
            }));
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            planner,
            new RecordingNavigationPresenter(),
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        await navigator.NavigateAsync(new TestRoutes.StoreRoute("home"));

        NavigationDiagnosticEvent planningCompleted = Assert.Single(
            observed,
            e => e.Kind == NavigationDiagnosticEventKind.PlanningCompleted);
        Assert.True(Assert.IsType<bool>(
            planningCompleted.Data[NavigationDiagnosticDataKeys.ContextualFallback]));
        Assert.False(planningCompleted.Data.ContainsKey(NavigationDiagnosticDataKeys.Reason));

        foreach (NavigationDiagnosticEvent diagnosticEvent in observed)
        {
            Assert.DoesNotContain(secret, diagnosticEvent.Message, StringComparison.Ordinal);
            foreach (object? value in diagnosticEvent.Data.Values)
            {
                Assert.DoesNotContain(
                    secret,
                    value?.ToString() ?? string.Empty,
                    StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void FullModeExposesRawEventAndRedactorFailureFallsBackToSafeData()
    {
        var capturingRedactor = new CapturingRedactor();
        var fullDiagnostics = new NavigationDiagnostics(
            options: new NavigationDiagnosticsOptions { DataMode = NavigationDiagnosticDataMode.Full },
            redactor: capturingRedactor);
        fullDiagnostics.Write(
            NavigationDiagnosticEventKind.AppLinkReceived,
            "operation",
            "raw-message",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.Uri] = "https://example.com/path?token=raw-secret"
            });

        Assert.Equal("raw-message", capturingRedactor.Input!.Message);
        Assert.Contains("raw-secret", capturingRedactor.Input.Data[NavigationDiagnosticDataKeys.Uri]!.ToString());

        var failingDiagnostics = new NavigationDiagnostics(
            options: new NavigationDiagnosticsOptions { DataMode = NavigationDiagnosticDataMode.Full },
            redactor: new ThrowingRedactor());
        NavigationDiagnosticEvent? fallback = null;
        failingDiagnostics.EventWritten += (_, diagnosticEvent) => fallback = diagnosticEvent;
        failingDiagnostics.Write(
            NavigationDiagnosticEventKind.AppLinkReceived,
            "operation",
            "raw-secret",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.Uri] = "https://example.com/path?token=raw-secret"
            });

        Assert.NotNull(fallback);
        Assert.Equal("https://example.com", fallback!.Data[NavigationDiagnosticDataKeys.Uri]);
        Assert.DoesNotContain("raw-secret", fallback.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FullModePreservesRawRedirectDiagnosticsAcrossEverySink()
    {
        RouterNavigationRequest request = RouterNavigationRequest.FromRoute(
            new SensitiveRedirectRoute("a [b]", "full-secret"),
            NavigationRequestSource.Test,
            "full-window-secret, window=injected-full-secret",
            disposition: RouterNavigationDisposition.ReplaceCurrent);
        string rawTarget = RouterNavigationDiagnostics.DescribeRedirectTarget(request);
        var logger = new CapturingLogger();
        var diagnostics = new NavigationDiagnostics(
            logger,
            new NavigationDiagnosticsOptions { DataMode = NavigationDiagnosticDataMode.Full });
        NavigationDiagnosticEvent? observed = null;
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;
        var observer = new CapturingObserver();
        diagnostics.AddObserver(observer);
        using var activity = new Activity("full-redirects").Start();

        diagnostics.Write(
            NavigationDiagnosticEventKind.RequestRedirected,
            "operation",
            "full-message-secret",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.RedirectFrom] = rawTarget,
                [NavigationDiagnosticDataKeys.RedirectTo] = rawTarget,
                [NavigationDiagnosticDataKeys.RedirectTrace] = $"{rawTarget} -> {rawTarget}"
            });

        Assert.NotNull(observed);
        Assert.Same(observed, observer.Event);
        Assert.Equal(rawTarget, observed!.Data[NavigationDiagnosticDataKeys.RedirectFrom]);
        Assert.Equal(rawTarget, activity.GetTagItem($"navigation.{NavigationDiagnosticDataKeys.RedirectFrom}"));
        Assert.Equal(observed.Data, Assert.Single(logger.Data));
        string observedFrom = Assert.IsType<string>(observed.Data[NavigationDiagnosticDataKeys.RedirectFrom]);
        Assert.Contains("full-secret", observedFrom, StringComparison.Ordinal);
        Assert.Contains("full-window-secret", observedFrom, StringComparison.Ordinal);
        Assert.Equal("full-message-secret", observed.Message);
    }

    [Fact]
    public void SafeModeSuppliesBuiltInSanitizedInputToCustomRedactor()
    {
        var redactor = new CapturingRedactor();
        var diagnostics = new NavigationDiagnostics(redactor: redactor);

        diagnostics.Write(
            NavigationDiagnosticEventKind.AppLinkReceived,
            "operation",
            "message-secret",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.Uri] = "https://user:password@example.com/path?token=query-secret",
                [NavigationDiagnosticDataKeys.ExceptionMessage] = "exception-secret"
            });

        Assert.NotNull(redactor.Input);
        Assert.Equal("https://example.com", redactor.Input!.Data[NavigationDiagnosticDataKeys.Uri]);
        Assert.False(redactor.Input.Data.ContainsKey(NavigationDiagnosticDataKeys.ExceptionMessage));
        Assert.DoesNotContain("secret", redactor.Input.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SafeModeSanitizerFailureFallsBackWithoutAffectingTheCaller()
    {
        var diagnostics = new NavigationDiagnostics();
        NavigationDiagnosticEvent? observed = null;
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;

        diagnostics.Write(
            NavigationDiagnosticEventKind.AppLinkReceived,
            "operation",
            "raw-message",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.Uri] = new ThrowingDiagnosticValue()
            });

        Assert.NotNull(observed);
        Assert.Equal("Navigation diagnostic: AppLinkReceived.", observed!.Message);
        Assert.Empty(observed.Data);
    }

    [Fact]
    public void LoggerFailureDoesNotPreventObserverDelivery()
    {
        var diagnostics = new NavigationDiagnostics(new ThrowingLogger());
        NavigationDiagnosticEvent? observed = null;
        diagnostics.EventWritten += (_, diagnosticEvent) => observed = diagnosticEvent;

        diagnostics.Write(
            NavigationDiagnosticEventKind.AppLinkReceived,
            "operation",
            "message");

        Assert.NotNull(observed);
        Assert.Equal(NavigationDiagnosticEventKind.AppLinkReceived, observed!.Kind);
    }

    [Fact]
    public async Task RouteMatchingFailureDiagnosticsIncludeRouteTableDetails()
    {
        var routeTable = RouteTable.Create(routes => routes.Map(
            "/products/{productId}",
            match => new InvalidProductRoute(match.Path<int>("productId")),
            format => format.PathParam("productId", route => route.ProductId)));
        var diagnostics = new NavigationDiagnostics();
        var events = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);
        var navigator = new RouterNavigator(
            routeTable,
            new TestPlanner(),
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        await Assert.ThrowsAsync<RouteNotMatchedException>(() => navigator
            .NavigateAsync(RouterNavigationRequest.FromUri(
                new Uri("https://example.com/products/not-a-number"), NavigationRequestSource.Test))
            .AsTask());

        var notMatched = Assert.Single(events, diagnosticEvent => diagnosticEvent.Kind == NavigationDiagnosticEventKind.RouteNotMatched);
        Assert.Equal(NavigationDiagnosticPhase.RouteMatching, notMatched.Phase);
        Assert.Equal(LogLevel.Warning, notMatched.Severity);
        Assert.Equal("route.value.invalid", notMatched.Data[NavigationDiagnosticDataKeys.RouteDiagnosticCode]);
        Assert.Equal("/products/{productId}", notMatched.Data[NavigationDiagnosticDataKeys.RouteTemplate]);
        Assert.Equal(typeof(InvalidProductRoute).FullName, notMatched.Data[NavigationDiagnosticDataKeys.RouteType]);
        Assert.True(notMatched.Data.ContainsKey(NavigationDiagnosticDataKeys.DurationMs));
    }

    [Theory]
    [InlineData(NavigationDiagnosticDataMode.Safe)]
    [InlineData(NavigationDiagnosticDataMode.Full)]
    public async Task DiagnosticsMirrorNavigationFailuresToLogger(NavigationDiagnosticDataMode mode)
    {
        var logger = new CapturingLogger();
        var diagnostics = new NavigationDiagnostics(logger, new NavigationDiagnosticsOptions { DataMode = mode });
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            new ThrowingPresenter(),
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => navigator
            .NavigateAsync(RouterNavigationRequest.FromRoute(
                new TestRoutes.StoreRoute("northwind"), NavigationRequestSource.Test))
            .AsTask());

        var presentationFailure = Assert.Single(logger.Entries, entry =>
            entry.Message.Contains(nameof(NavigationDiagnosticEventKind.PresentationFailed), StringComparison.Ordinal));
        var navigationFailure = Assert.Single(logger.Entries, entry =>
            entry.Message.Contains(nameof(NavigationDiagnosticEventKind.NavigationFailed), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Error, presentationFailure.Level);
        Assert.Equal(LogLevel.Error, navigationFailure.Level);
        Exception? expectedException = mode == NavigationDiagnosticDataMode.Full ? exception : null;
        Assert.Same(expectedException, presentationFailure.Exception);
        Assert.Same(expectedException, navigationFailure.Exception);
    }

    [Theory]
    [InlineData(NavigationDiagnosticDataMode.Safe)]
    [InlineData(NavigationDiagnosticDataMode.Full)]
    public void DiagnosticsMirrorObserverFailuresToLogger(NavigationDiagnosticDataMode mode)
    {
        var logger = new CapturingLogger();
        var diagnostics = new NavigationDiagnostics(logger, new NavigationDiagnosticsOptions { DataMode = mode });
        var exception = new InvalidOperationException("Observer failed.");
        diagnostics.EventWritten += (_, diagnosticEvent) =>
        {
            if (diagnosticEvent.Kind == NavigationDiagnosticEventKind.PlanningStarted)
                throw exception;
        };

        diagnostics.Write(NavigationDiagnosticEventKind.PlanningStarted, "operation", "Planning started.");

        var observerFailure = Assert.Single(logger.Entries, entry =>
            entry.Message.Contains(nameof(NavigationDiagnosticEventKind.DiagnosticObserverFailed), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Error, observerFailure.Level);
        Assert.Same(mode == NavigationDiagnosticDataMode.Full ? exception : null, observerFailure.Exception);
    }

    [Fact]
    public async Task NavigatorEmitsActivityTagsAndEvents()
    {
        var activityLock = new object();
        var stoppedActivities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NavigationActivitySources.DefaultName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                lock (activityLock)
                {
                    stoppedActivities.Add(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var parentActivity = new Activity("RouterActivityTest").Start();

        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            NullNavigationPresenter.Instance);

        var incomingUri = new Uri("https://example.com/stores/northwind/products/123?variant=blue&promo=spring");
        await navigator.NavigateAsync(RouterNavigationRequest.FromUri(
            incomingUri,
            NavigationRequestSource.Test,
            provenance: new NavigationRequestProvenance(
                provider: "branch",
                originalUri: incomingUri,
                correlationId: "correlation-1",
                attributes: new Dictionary<string, string?>
                {
                    ["campaign"] = "spring"
                })));

        Activity[] stoppedActivitySnapshot;
        lock (activityLock)
        {
            stoppedActivitySnapshot = stoppedActivities.ToArray();
        }

        var activity = Assert.Single(
            stoppedActivitySnapshot,
            candidate => candidate.DisplayName == "Navigation.Navigate" &&
                         candidate.ParentId == parentActivity.Id);
        Assert.Equal("Test", activity.Tags.Single(tag => tag.Key == "navigation.source").Value);
        Assert.DoesNotContain(activity.Tags, tag => tag.Key.StartsWith("navigation.provenance.", StringComparison.Ordinal));
        Assert.DoesNotContain(activity.TagObjects, tag =>
            tag.Key == "navigation.provenance.correlation_id");
        Assert.Equal(typeof(TestRoutes.ProductDetailRoute).FullName, activity.Tags.Single(tag => tag.Key == "navigation.route_type").Value);
        Assert.Equal("/stores/{storeId}/products/{productId:int}", activity.Tags.Single(tag => tag.Key == "navigation.route_template").Value);
        Assert.Contains(activity.Events, activityEvent => activityEvent.Name == nameof(NavigationDiagnosticEventKind.RouteMatched));
        string activityText = string.Join(
            "|",
            activity.TagObjects.Select(static tag => $"{tag.Key}:{tag.Value}")
                .Concat(activity.Events.SelectMany(static activityEvent =>
                    activityEvent.Tags.Select(tag => $"{tag.Key}:{tag.Value}"))));
        Assert.DoesNotContain("correlation-1", activityText, StringComparison.Ordinal);
        Assert.DoesNotContain("spring", activityText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ActivityListenerFailurePoint.Sample, TracedRouterOperation.Navigate)]
    [InlineData(ActivityListenerFailurePoint.Sample, TracedRouterOperation.Back)]
    [InlineData(ActivityListenerFailurePoint.Sample, TracedRouterOperation.Reconcile)]
    [InlineData(ActivityListenerFailurePoint.Start, TracedRouterOperation.Navigate)]
    [InlineData(ActivityListenerFailurePoint.Start, TracedRouterOperation.Back)]
    [InlineData(ActivityListenerFailurePoint.Start, TracedRouterOperation.Reconcile)]
    [InlineData(ActivityListenerFailurePoint.Stop, TracedRouterOperation.Navigate)]
    [InlineData(ActivityListenerFailurePoint.Stop, TracedRouterOperation.Back)]
    [InlineData(ActivityListenerFailurePoint.Stop, TracedRouterOperation.Reconcile)]
    public async Task ActivityListenerFailuresDoNotAffectRouterOperations(
        ActivityListenerFailurePoint failurePoint,
        TracedRouterOperation operation)
    {
        string activityName = operation switch
        {
            TracedRouterOperation.Navigate => "Navigation.Navigate",
            TracedRouterOperation.Back => "Navigation.Back",
            TracedRouterOperation.Reconcile => "Navigation.Reconcile",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        var failureEnabled = new AsyncLocal<bool>();
        using var parentActivity = new Activity("FaultingActivityListenerTest").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NavigationActivitySources.DefaultName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
            {
                if (!failureEnabled.Value ||
                    !string.Equals(options.Name, activityName, StringComparison.Ordinal))
                {
                    return ActivitySamplingResult.None;
                }

                if (failurePoint == ActivityListenerFailurePoint.Sample)
                    throw new InvalidOperationException("Sampling failed.");

                return ActivitySamplingResult.AllData;
            },
            ActivityStarted = activity =>
            {
                if (failureEnabled.Value &&
                    failurePoint == ActivityListenerFailurePoint.Start &&
                    string.Equals(activity.OperationName, activityName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Activity start failed.");
                }
            },
            ActivityStopped = activity =>
            {
                if (failureEnabled.Value &&
                    failurePoint == ActivityListenerFailurePoint.Stop &&
                    string.Equals(activity.OperationName, activityName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Activity stop failed.");
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var initialState = new NavigationState(new[]
        {
            new WindowNode(
                "main",
                new StackNode("stack", new[]
                {
                    new RouteEntry("home", new TestRoutes.StoreRoute("home")),
                    new RouteEntry("detail", new TestRoutes.StoreRoute("detail"))
                }))
        }, "main");
        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { InitialState = initialState });

        failureEnabled.Value = true;
        try
        {
            switch (operation)
            {
                case TracedRouterOperation.Navigate:
                {
                    NavigationResult result = await navigator.NavigateAsync(
                        RouterNavigationRequest.FromRoute(
                            new TestRoutes.StoreRoute("navigated"),
                            NavigationRequestSource.Test));

                    Assert.True(result.Presented);
                    Assert.Equal("navigated", Assert.IsType<TestRoutes.StoreRoute>(result.Route).StoreId);
                    break;
                }
                case TracedRouterOperation.Back:
                {
                    BackNavigationResult result = await navigator.BackAsync();

                    Assert.Equal(BackNavigationStatus.Completed, result.Status);
                    var stack = Assert.IsType<StackNode>(navigator.CurrentState.ActiveWindow!.Root);
                    Assert.Single(stack.Entries);
                    Assert.Equal("home", Assert.IsType<TestRoutes.StoreRoute>(stack.Top!.Route).StoreId);
                    break;
                }
                case TracedRouterOperation.Reconcile:
                {
                    var route = new TestRoutes.StoreRoute("reconciled");
                    var targetState = new NavigationState(new[]
                    {
                        new WindowNode(
                            "main",
                            new StackNode("stack", new[] { new RouteEntry("reconciled", route) }))
                    }, "main");
                    NavigationResult result = await navigator.ReconcileAsync(
                        new NavigationReconciliation(
                            navigator.CurrentState,
                            targetState,
                            NavigationReconciliationSource.HostBack,
                            route,
                            "test reconciliation"));

                    Assert.False(result.Presented);
                    Assert.Equal(route, result.Route);
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }

            Assert.Single(navigator.History.Entries);
            Assert.Same(parentActivity, Activity.Current);
        }
        finally
        {
            failureEnabled.Value = false;
        }
    }

    [Fact]
    public async Task ReconciliationEmitsDiagnosticsAndUpdatesHistory()
    {
        var diagnostics = new NavigationDiagnostics();
        var events = new List<NavigationDiagnosticEventKind>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent.Kind);

        var navigator = new RouterNavigator(
            TestRoutes.CreateTable(),
            new TestPlanner(),
            NullNavigationPresenter.Instance,
            new RouterNavigatorOptions { Diagnostics = diagnostics });

        var state = new NavigationState(new[]
        {
            new WindowNode("main", new StackNode("stack", new[] { new RouteEntry("home", new TestRoutes.StoreRoute("northwind")) }))
        }, "main");

        await navigator.ReconcileAsync(new NavigationReconciliation(
            navigator.CurrentState,
            state,
            NavigationReconciliationSource.HostBack,
            new TestRoutes.StoreRoute("northwind"),
            "test reconciliation"));

        Assert.Contains(NavigationDiagnosticEventKind.PresentationStarted, events);
        Assert.Contains(NavigationDiagnosticEventKind.PresentationCompleted, events);
        Assert.Contains(NavigationDiagnosticEventKind.ReconciliationStarted, events);
        Assert.Contains(NavigationDiagnosticEventKind.ReconciliationCompleted, events);
        Assert.Single(navigator.History.Entries);
        Assert.Equal(NavigationRequestSource.HostReconciliation, navigator.History.Current!.Request.Source);
    }

    [Fact]
    public void PresenterLifecycleDiagnosticsUsePresentationPhaseAndStableKeys()
    {
        var diagnostics = FullDiagnostics();
        var events = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);

        diagnostics.Write(
            NavigationDiagnosticEventKind.PresentationPageCreated,
            "operation",
            "created",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.PageType] = "SamplePage",
                [NavigationDiagnosticDataKeys.HostId] = "root",
                [NavigationDiagnosticDataKeys.BranchId] = "catalog",
                [NavigationDiagnosticDataKeys.RouteEntryId] = "product",
                [NavigationDiagnosticDataKeys.ModalId] = "modal",
                [NavigationDiagnosticDataKeys.HandlerName] = "Page.Disappearing"
            });

        diagnostics.Write(
            NavigationDiagnosticEventKind.PresentationPresenterDisposed,
            "operation",
            "disposed");

        var pageCreated = Assert.Single(events, diagnosticEvent =>
            diagnosticEvent.Kind == NavigationDiagnosticEventKind.PresentationPageCreated);
        Assert.Equal(NavigationDiagnosticPhase.Presentation, pageCreated.Phase);
        Assert.Equal(LogLevel.Debug, pageCreated.Severity);
        Assert.Equal("SamplePage", pageCreated.Data[NavigationDiagnosticDataKeys.PageType]);
        Assert.Equal("root", pageCreated.Data[NavigationDiagnosticDataKeys.HostId]);
        Assert.Equal("catalog", pageCreated.Data[NavigationDiagnosticDataKeys.BranchId]);
        Assert.Equal("product", pageCreated.Data[NavigationDiagnosticDataKeys.RouteEntryId]);
        Assert.Equal("modal", pageCreated.Data[NavigationDiagnosticDataKeys.ModalId]);
        Assert.Equal("Page.Disappearing", pageCreated.Data[NavigationDiagnosticDataKeys.HandlerName]);

        var presenterDisposed = Assert.Single(events, diagnosticEvent =>
            diagnosticEvent.Kind == NavigationDiagnosticEventKind.PresentationPresenterDisposed);
        Assert.Equal(NavigationDiagnosticPhase.Presentation, presenterDisposed.Phase);
        Assert.Equal(LogLevel.Information, presenterDisposed.Severity);
    }

    [Fact]
    public void StartupDiagnosticsUseStartupPhaseAndStableKeys()
    {
        var diagnostics = FullDiagnostics();
        var events = new List<NavigationDiagnosticEvent>();
        diagnostics.EventWritten += (_, diagnosticEvent) => events.Add(diagnosticEvent);

        diagnostics.Write(
            NavigationDiagnosticEventKind.StartupStarted,
            "operation",
            "startup",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.WindowId] = "main",
                [NavigationDiagnosticDataKeys.AppLinkGraceMs] = 250d
            });

        diagnostics.Write(
            NavigationDiagnosticEventKind.StartupCompleted,
            "operation",
            "complete",
            new Dictionary<string, object?>
            {
                [NavigationDiagnosticDataKeys.WindowId] = "main",
                [NavigationDiagnosticDataKeys.StartupOutcome] = "FallbackNavigated"
            });

        var startupStarted = Assert.Single(events, diagnosticEvent =>
            diagnosticEvent.Kind == NavigationDiagnosticEventKind.StartupStarted);
        Assert.Equal(NavigationDiagnosticPhase.Startup, startupStarted.Phase);
        Assert.Equal(LogLevel.Debug, startupStarted.Severity);
        Assert.Equal("main", startupStarted.Data[NavigationDiagnosticDataKeys.WindowId]);
        Assert.Equal(250d, startupStarted.Data[NavigationDiagnosticDataKeys.AppLinkGraceMs]);

        var startupCompleted = Assert.Single(events, diagnosticEvent =>
            diagnosticEvent.Kind == NavigationDiagnosticEventKind.StartupCompleted);
        Assert.Equal(NavigationDiagnosticPhase.Startup, startupCompleted.Phase);
        Assert.Equal(LogLevel.Information, startupCompleted.Severity);
        Assert.Equal("FallbackNavigated", startupCompleted.Data[NavigationDiagnosticDataKeys.StartupOutcome]);
    }

    private sealed record InvalidProductRoute(int ProductId) : AppRoute;

    public enum ActivityListenerFailurePoint
    {
        Sample,
        Start,
        Stop
    }

    public enum TracedRouterOperation
    {
        Navigate,
        Back,
        Reconcile
    }

    private sealed record SensitiveRedirectRoute(string Value, string Token) : AppRoute;

    private static NavigationDiagnostics FullDiagnostics() => new(
        options: new NavigationDiagnosticsOptions { DataMode = NavigationDiagnosticDataMode.Full });

    private sealed class TestPlanner : IAppNavigationPlanner
    {
        public ValueTask<NavigationPlan> CreatePlanAsync(
            NavigationPlanningContext context,
            CancellationToken cancellationToken = default)
        {
            var state = new NavigationState(new[]
            {
                new WindowNode("main", new StackNode("stack", new[] { new RouteEntry("route", context.Route) }))
            }, "main");

            return ValueTask.FromResult(new NavigationPlan(state));
        }
    }

    private sealed class ThrowingPresenter : INavigationPresenter
    {
        public event EventHandler<NavigationReconciliationRequestedEventArgs>? ReconciliationRequested
        {
            add { }
            remove { }
        }

        public ValueTask ApplyAsync(
            NavigationPlan plan,
            NavigationPresentationContext context,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Presentation failed.");
        }
    }

    private sealed class CapturingLogger(LogLevel minimumLevel = LogLevel.Trace) : ILogger
    {
        public List<LogEntry> Entries { get; } = new();

        public List<IReadOnlyDictionary<string, object?>> Data { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= minimumLevel;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> properties &&
                properties.FirstOrDefault(static pair => pair.Key is "Data" or "@Data").Value is
                    IReadOnlyDictionary<string, object?> data)
            {
                Data.Add(data);
            }
        }
    }

    private sealed class CapturingRedactor : INavigationDiagnosticRedactor
    {
        public NavigationDiagnosticEvent? Input { get; private set; }

        public NavigationDiagnosticEvent Redact(NavigationDiagnosticEvent diagnosticEvent)
        {
            Input = diagnosticEvent;
            return diagnosticEvent;
        }
    }

    private sealed class CapturingObserver : INavigationDiagnosticObserver
    {
        public NavigationDiagnosticEvent? Event { get; private set; }

        public void OnNavigationDiagnosticEvent(NavigationDiagnosticEvent diagnosticEvent)
        {
            Event = diagnosticEvent;
        }
    }

    private sealed class ThrowingRedactor : INavigationDiagnosticRedactor
    {
        public NavigationDiagnosticEvent Redact(NavigationDiagnosticEvent diagnosticEvent) =>
            throw new InvalidOperationException("redactor-secret");
    }

    private sealed class ThrowingDiagnosticValue
    {
        public override string ToString() => throw new InvalidOperationException("value-secret");
    }

    private sealed class ThrowingLogger(bool throwOnLevelCheck = false) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            throwOnLevelCheck ? throw new InvalidOperationException("logger-level-secret") : true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("logger-secret");
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);
}
