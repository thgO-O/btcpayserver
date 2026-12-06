using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Plugins;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using Newtonsoft.Json;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace BTCPayServer.Tests;

[Trait("Playwright", "Playwright")]
[Collection(nameof(NonParallelizableCollectionDefinition))]
public class PluginManagerPlaywrightTests(ITestOutputHelper helper) : UnitTestBase(helper)
{
    private const string PluginIdentifier = "BTCPayServer.Tests.CrashPlugin";
    private const string CrashPath = "/test/crashing-plugin";
    private const string FailureMessage = "Expected runtime failure from the crashing test plugin.";
    private const string ManagedPluginIdentifier = "BTCPayServer.Tests.InventoryExport";
    private const string ManagedPluginName = "Inventory Export";
    private const string ManagedPluginSlug = "inventory-export";
    private const string ManagedPluginVersion = "1.1.0";
    private const string ManagedPluginReleaseNotes = "Improve CSV exports for large inventories.\nDocument the release labels.";
    private const string LongFallbackPluginIdentifier = "BTCPayServer.Tests.PluginWithAnIntentionallyLongFallbackIdentifier";
    private const string BuilderBaseUrl = "https://review-builder.invalid/team/";
    private const string InstalledPluginsPath = "/server/plugins";

    [Fact]
    public async Task ShowsRuntimeFailureForAutomaticallyDisabledPlugin()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        // Chromium allows clipboard access over HTTP on loopback.
        s.Server.PayTester.HostName = "127.0.0.1";
        await InstallCrashPlugin(s, new Version(1, 2, 3));

        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.SkipWizard();

        await s.GoToUrl(CrashPath, ignoreResponse: true);
        await s.Server.PayTester.RestartAsync();

        await s.GoToUrl("/server/plugins");
        var disabledPlugin = s.Page.Locator(".installed-plugins__row")
            .Filter(new LocatorFilterOptions { HasText = PluginIdentifier });
        await Expect(disabledPlugin).ToBeVisibleAsync();
        var trigger = disabledPlugin.Locator(".plugin-failure__trigger");
        await trigger.ClickAsync();
        var failure = s.Page.GetByRole(AriaRole.Dialog, new() { Name = "Failure details" });
        await Expect(failure).ToBeVisibleAsync();
        await Expect(failure).ToContainTextAsync("Runtime request");
        await Expect(failure).ToContainTextAsync("Confirmed");
        await Expect(failure).ToContainTextAsync(FailureMessage);
        await Expect(failure.Locator(".plugin-failure__details"))
            .ToContainTextAsync("CrashPlugin");
        await s.Page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var copy = failure.Locator(".plugin-failure__copy");
        await copy.ClickAsync();
        await Expect(copy).ToContainTextAsync("Copied");
        Assert.Contains(FailureMessage, await s.Page.EvaluateAsync<string>("navigator.clipboard.readText()"));
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(failure).ToBeHiddenAsync();
        await Expect(trigger).ToBeFocusedAsync();
    }

    [Fact]
    public async Task DisablesPluginWhenManifestVersionDoesNotMatch()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await InstallCrashPlugin(s, new Version(9, 9));

        await Assert.ThrowsAsync<ConfigException>(() => s.Server.StartAsync());
        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.SkipWizard();

        await s.GoToUrl("/server/plugins");
        var disabledPlugin = s.Page.Locator(".installed-plugins__row")
            .Filter(new LocatorFilterOptions { HasText = PluginIdentifier });
        await Expect(disabledPlugin).ToBeVisibleAsync();
        await disabledPlugin.Locator(".plugin-failure__trigger").ClickAsync();
        var failure = s.Page.GetByRole(AriaRole.Dialog, new() { Name = "Failure details" });
        await Expect(failure).ToContainTextAsync("Plugin validation");
        await Expect(failure).ToContainTextAsync("The plugin version does not match its manifest.");
        await Expect(failure).ToContainTextAsync("Expected 9.9, but loaded 1.2.3");
    }

    [Fact]
    public async Task DisablesPluginWhenAssemblyIdentifierDoesNotMatch()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        const string assemblyIdentifier = "BTCPayServer.Tests.UnexpectedPlugin";
        await InstallCrashPlugin(s, new Version(1, 2, 3), assemblyIdentifier);

        await Assert.ThrowsAsync<ConfigException>(() => s.Server.StartAsync());
        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.SkipWizard();

        await s.GoToUrl("/server/plugins");
        var disabledPlugin = s.Page.Locator(".installed-plugins__row")
            .Filter(new LocatorFilterOptions { HasText = PluginIdentifier });
        await Expect(disabledPlugin).ToBeVisibleAsync();
        await disabledPlugin.Locator(".plugin-failure__trigger").ClickAsync();
        var failure = s.Page.GetByRole(AriaRole.Dialog, new() { Name = "Failure details" });
        await Expect(failure).ToContainTextAsync("Plugin discovery");
        await Expect(failure).ToContainTextAsync("The plugin identifier does not match.");
        await Expect(failure).ToContainTextAsync(
            $"Expected {PluginIdentifier}, but found: {assemblyIdentifier}");
    }

    [Fact]
    public async Task UpdatesAndCancelsPluginFromReleaseNotesAtMobileWidth()
    {
        var publication = new
        {
            projectSlug = ManagedPluginSlug,
            buildId = 1,
            changelog = ManagedPluginReleaseNotes,
            manifestInfo = new
            {
                identifier = ManagedPluginIdentifier,
                name = "Remote name must not replace the installed plugin name",
                version = ManagedPluginVersion
            }
        };
        var publishedVersionJson = JsonConvert.SerializeObject(publication);
        var updatesJson = JsonConvert.SerializeObject(new[] { publication });
        // A release published after the page loads must not change the version being scheduled.
        var newerPublication = publication with
        {
            buildId = 2,
            manifestInfo = publication.manifestInfo with { version = "1.2.0" }
        };
        var versionsJson = JsonConvert.SerializeObject(new[] { publication, newerPublication });
        var versionRoute = $"/team/api/v1/plugins/[{ManagedPluginIdentifier}]/versions/{ManagedPluginVersion}";
        using var builder = new HttpClient(new TestHttpMessageHandler(request =>
        {
            var route = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post && route == "/team/api/v1/plugins/updates")
                return TestHttpMessageHandler.JsonResponse(updatesJson);
            if (request.Method == HttpMethod.Get && route == $"/team/api/v1/plugins/{ManagedPluginIdentifier}")
                return TestHttpMessageHandler.JsonResponse(versionsJson);
            if (request.Method == HttpMethod.Get && route == versionRoute)
                return TestHttpMessageHandler.JsonResponse(publishedVersionJson);
            if (request.Method == HttpMethod.Get && route == versionRoute + "/download")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x50, 0x4b]) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri(BuilderBaseUrl)
        };
        await using var s = CreatePlaywrightTester(newDb: true);
        var pluginDir = Path.Combine(TestUtils.TestDirectory, s.Server.Scope, "pay", "plugins");
        Directory.CreateDirectory(pluginDir);
        s.Server.PayTester.PluginDir = pluginDir;
        s.Server.PayTester.ConfigureServices = services =>
        {
            services.AddSingleton<IBTCPayServerPlugin>(
                new InstalledPluginFixture(ManagedPluginIdentifier, ManagedPluginName, new Version(1, 0, 0)));
            services.AddSingleton<IBTCPayServerPlugin>(
                new InstalledPluginFixture(LongFallbackPluginIdentifier, null, new Version(1, 0, 0)));
            services.RemoveAll<PluginBuilderClient>();
            services.AddSingleton(new PluginBuilderClient(builder));
        };

        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.SkipWizard();
        await s.Page.SetViewportSizeAsync(390, 844);
        await s.GoToUrl("/server/plugins");

        var rows = s.Page.Locator(".installed-plugins__row");
        var pluginRow = rows.Filter(new LocatorFilterOptions { HasText = ManagedPluginName });
        await Expect(rows).ToHaveCountAsync(2);
        await Expect(pluginRow).ToBeVisibleAsync();
        await Expect(pluginRow.Locator(".installed-plugins__details-link"))
            .ToHaveAttributeAsync("href", $"{BuilderBaseUrl}public/plugins/{ManagedPluginSlug}");

        await pluginRow.Locator(".installed-plugins__release-notes-trigger").ClickAsync();
        var releaseNotes = s.Page.GetByRole(AriaRole.Dialog, new() { Name = "Release notes" });
        await Expect(releaseNotes).ToContainTextAsync($"Version {ManagedPluginVersion}");
        await Expect(releaseNotes).ToContainTextAsync(ManagedPluginReleaseNotes);
        await releaseNotes.GetByRole(AriaRole.Button, new() { Name = "Update", Exact = true }).ClickAsync();

        await Expect(pluginRow).ToContainTextAsync("Update pending");
        await Expect(pluginRow).ToContainTextAsync(ManagedPluginVersion);
        var pendingCommand = Assert.Single(PluginManager.GetPendingCommands(pluginDir));
        Assert.Equal("install", pendingCommand.command);
        Assert.Equal(ManagedPluginIdentifier, pendingCommand.plugin);
        var pendingManifest = JsonConvert.DeserializeObject<PluginService.AvailablePlugin>(
            await File.ReadAllTextAsync(Path.Combine(pluginDir, ManagedPluginIdentifier + ".json")));
        Assert.Equal(new Version(ManagedPluginVersion), pendingManifest!.Version);

        await pluginRow.GetByRole(AriaRole.Button, new()
        {
            Name = $"Cancel pending change: {ManagedPluginName}",
            Exact = true
        }).ClickAsync();
        await Expect(pluginRow).Not.ToContainTextAsync("Update pending");
        await Expect(pluginRow.Locator(".installed-plugins__release-notes-trigger")).ToBeVisibleAsync();
        Assert.Empty(PluginManager.GetPendingCommands(pluginDir));
        Assert.False(File.Exists(Path.Combine(pluginDir, ManagedPluginIdentifier + PluginManager.BTCPayPluginSuffix)));
        Assert.False(File.Exists(Path.Combine(pluginDir, ManagedPluginIdentifier + ".json")));

        var fallbackRow = rows.Filter(new LocatorFilterOptions { HasText = LongFallbackPluginIdentifier });
        await Expect(fallbackRow).ToBeVisibleAsync();
        var pageWidths = await s.Page.EvaluateAsync<int[]>(
            "() => [document.documentElement.clientWidth, document.documentElement.scrollWidth]");
        Assert.True(pageWidths[1] <= pageWidths[0],
            $"The installed plugins page overflowed horizontally ({pageWidths[1]}px > {pageWidths[0]}px).");
    }

    [Theory]
    [InlineData("/server/plugins")]
    [InlineData("/server/plugins/directory")]
    public async Task RestartsFromPluginPage(string pagePath)
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var pluginDir = Path.Combine(TestUtils.TestDirectory, s.Server.Scope, "pay", "plugins");
        s.Server.PayTester.PluginDir = pluginDir;
        var restartRequested = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Server.PayTester.ConfigureServices = services => services.Configure<MvcOptions>(options =>
            options.Filters.Add(new RestartRequestTimingFilter(restartRequested)));
        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.SkipWizard();

        var maintenance = await s.Page.APIRequest.GetAsync(new Uri(s.ServerUri, "/server/maintenance").AbsoluteUri);
        Assert.Equal(404, maintenance.Status);

        PluginManager.QueueCommands(pluginDir, ("delete", "RestartFixture"));
        await s.Page.RouteAsync(url => !url.StartsWith(s.ServerUri.AbsoluteUri, StringComparison.Ordinal), route => route.AbortAsync());
        await s.GoToUrl(pagePath);

        var stopped = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = s.Server.PayTester.GetService<IHostApplicationLifetime>();
        using var registration = lifetime.ApplicationStopping.Register(() => stopped.TrySetResult(Stopwatch.GetTimestamp()));
        await ClickRestartAndAssertRedirect(s, pagePath);

        var requestTimestamp = await restartRequested.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var stoppingTimestamp = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var gracePeriod = Stopwatch.GetElapsedTime(requestTimestamp, stoppingTimestamp);
        Assert.True(gracePeriod >= TimeSpan.FromSeconds(2.75), $"Restart began after only {gracePeriod.TotalMilliseconds:F0} ms.");
    }

    [Fact]
    public async Task ReturnsToInstalledPluginsWhenPluginCatalogStallsDuringRestart()
    {
        const string dependencyIdentifier = "BTCPayServer.Tests.InventoryDependency";
        const string dependencyName = "Inventory Dependency";
        var updatesJson = JsonConvert.SerializeObject(new[]
        {
            new
            {
                projectSlug = ManagedPluginSlug,
                buildId = 1,
                manifestInfo = new
                {
                    identifier = ManagedPluginIdentifier,
                    name = ManagedPluginName,
                    version = ManagedPluginVersion,
                    dependencies = new[] { new { identifier = dependencyIdentifier, condition = ">=1.0.0" } }
                }
            }
        });
        var httpContextAccessor = new HttpContextAccessor();
        var catalog = new StallingPluginCatalog(updatesJson, httpContextAccessor);
        using var builder = new HttpClient(catalog) { BaseAddress = new Uri(BuilderBaseUrl) };
        await using var s = CreatePlaywrightTester(newDb: true);
        var pluginDir = Path.Combine(TestUtils.TestDirectory, s.Server.Scope, "pay", "plugins");
        s.Server.PayTester.PluginDir = pluginDir;
        s.Server.PayTester.ConfigureServices = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IHttpContextAccessor>(httpContextAccessor));
            services.AddSingleton<IBTCPayServerPlugin>(new InstalledPluginFixture(dependencyIdentifier, dependencyName, new Version(1, 0, 0)));
            services.RemoveAll<PluginBuilderClient>();
            services.AddSingleton(new PluginBuilderClient(builder));
        };

        try
        {
            await s.StartAsync();
            await s.RegisterNewUser(true);
            await s.SkipWizard();

            // A pending upload without a local manifest relies on the catalog for its dependencies.
            PluginManager.QueueCommands(pluginDir, ("install", ManagedPluginIdentifier));
            Assert.False(File.Exists(Path.Combine(pluginDir, ManagedPluginIdentifier + ".json")));

            await s.GoToUrl(InstalledPluginsPath);
            var plugins = s.Page.Locator(".installed-plugins");
            var uninstallDependency = plugins.GetByRole(AriaRole.Button, new() { Name = $"Uninstall: {dependencyName}", Exact = true });
            var upload = plugins.GetByRole(AriaRole.Button, new() { Name = "Upload plugin", Exact = true });
            var restart = plugins.GetByRole(AriaRole.Button, new() { Name = "Restart now", Exact = true });
            await Expect(uninstallDependency).ToBeDisabledAsync();
            Assert.Equal(1, catalog.PageRequests);

            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lifetime = s.Server.PayTester.GetService<IHostApplicationLifetime>();
            using var registration = lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
            await ClickRestartAndAssertRedirect(s, InstalledPluginsPath);
            await Expect(plugins.GetByRole(AriaRole.Row).Filter(new() { HasText = dependencyName })).ToBeVisibleAsync();
            await Expect(plugins.GetByRole(AriaRole.Row).Filter(new() { HasText = ManagedPluginIdentifier }))
                .ToContainTextAsync("Installation pending");
            await Expect(plugins.Locator("form[method=post]")).ToHaveCountAsync(0);
            await Expect(upload).ToHaveCountAsync(0);
            await Expect(restart).ToHaveCountAsync(0);
            await Expect(uninstallDependency.And(plugins.Locator("button:enabled"))).ToHaveCountAsync(0);
            Assert.Equal(1, catalog.PageRequests);

            catalog.Resume();
            await s.GoToUrl(InstalledPluginsPath);
            await Expect(upload).ToBeEnabledAsync();
            await Expect(restart).ToBeEnabledAsync();
            await Expect(uninstallDependency).ToBeDisabledAsync();
            Assert.Equal(2, catalog.PageRequests);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            builder.CancelPendingRequests();
        }
    }

    private static async Task ClickRestartAndAssertRedirect(PlaywrightTester s, string pagePath)
    {
        var response = await s.Page.RunAndWaitForResponseAsync(
            () => s.Page.GetByRole(AriaRole.Button, new() { Name = "Restart now", Exact = true }).ClickAsync(),
            r => r.Request.Method == "POST" && r.Request.IsNavigationRequest);

        Assert.Equal(302, response.Status);
        Assert.Equal(pagePath, await response.HeaderValueAsync("location"));
        await Expect(s.Page).ToHaveURLAsync(new Uri(s.ServerUri, pagePath).AbsoluteUri);
        await Expect(s.Page.GetByText("BTCPay will restart momentarily.", new() { Exact = true })).ToBeVisibleAsync();
    }

    private sealed class RestartRequestTimingFilter(TaskCompletionSource<long> restartRequested) : IActionFilter
    {
        public void OnActionExecuting(ActionExecutingContext context)
        {
            var request = context.HttpContext.Request;
            if (HttpMethods.IsPost(request.Method) && request.Path == "/server/plugins/restart")
                restartRequested.TrySetResult(Stopwatch.GetTimestamp());
        }

        public void OnActionExecuted(ActionExecutedContext context) { }
    }

    private sealed class StallingPluginCatalog(string updatesJson, IHttpContextAccessor httpContextAccessor) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pageRequests;
        public int PageRequests => Volatile.Read(ref _pageRequests);

        public void Resume() => _resumed.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Observe the page's catalog calls independently of the background update fetcher.
            var pageRequest = httpContextAccessor.HttpContext?.Request;
            var fromInstalledPlugins = pageRequest is not null && HttpMethods.IsGet(pageRequest.Method) && pageRequest.Path == InstalledPluginsPath;
            if (fromInstalledPlugins && Interlocked.Increment(ref _pageRequests) > 1)
                await _resumed.Task.WaitAsync(cancellationToken);

            if (request.Method != HttpMethod.Post || request.RequestUri!.AbsolutePath != "/team/api/v1/plugins/updates")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            return TestHttpMessageHandler.JsonResponse(fromInstalledPlugins ? updatesJson : "[]");
        }
    }

    private static async Task InstallCrashPlugin(
        PlaywrightTester s,
        Version manifestVersion,
        string assemblyIdentifier = PluginIdentifier)
    {
        var pluginDir = Path.Combine(TestUtils.TestDirectory, s.Server.Scope, "pay", "plugins");
        var installedPluginDir = Path.Combine(pluginDir, PluginIdentifier);
        Directory.CreateDirectory(installedPluginDir);
        CompileCrashPlugin(
            Path.Combine(installedPluginDir, PluginIdentifier + ".dll"),
            assemblyIdentifier);
        await File.WriteAllTextAsync(
            Path.Combine(installedPluginDir, PluginIdentifier + ".json"),
            JsonConvert.SerializeObject(new PluginService.AvailablePlugin
            {
                Identifier = PluginIdentifier,
                Name = "Crashing test plugin",
                Version = manifestVersion,
                Description = "Throws an expected exception for plugin crash diagnostics tests."
            }));
        s.Server.PayTester.PluginDir = pluginDir;
    }

    private static void CompileCrashPlugin(string assemblyPath, string assemblyIdentifier)
    {
        var source = $$"""
            using System;
            using System.Threading.Tasks;
            using BTCPayServer.Abstractions.Models;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Http;

            namespace BTCPayServer.Tests.Plugins;

            public class CrashPlugin : BaseBTCPayServerPlugin
            {
                public override string Identifier => "{{assemblyIdentifier}}";
                public override string Name => "Crashing test plugin";
                public override string Description => "Throws an expected exception for plugin crash diagnostics tests.";
                public override Version Version => new(1, 2, 3);

                public override void Execute(IApplicationBuilder applicationBuilder,
                    IServiceProvider applicationBuilderApplicationServices)
                {
                    applicationBuilder.Map("{{CrashPath}}", crashApp => crashApp.Run(Crash));
                }

                private static Task Crash(HttpContext context)
                {
                    throw new InvalidOperationException("{{FailureMessage}}");
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(BaseBTCPayServerPlugin).Assembly.Location));
        var compilation = CSharpCompilation.Create(
            $"{PluginIdentifier}.{Guid.NewGuid():N}",
            [CSharpSyntaxTree.ParseText(source, path: "CrashPlugin.cs")],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(assemblyPath);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    private sealed class InstalledPluginFixture(string identifier, string name, Version version)
        : BaseBTCPayServerPlugin
    {
        public override string Identifier => identifier;
        public override string Name => name;
        public override Version Version => version;
        public override string Description => name ?? identifier;
    }
}
