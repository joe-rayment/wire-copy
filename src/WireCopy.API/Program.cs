// <copyright file="Program.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using CommandLine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WireCopy.Application.DTOs.Documents;
using WireCopy.Application.Interfaces;
using WireCopy.Application.Interfaces.Browser;
using WireCopy.Infrastructure.Bookmarks;
using WireCopy.Infrastructure.Browser;
using WireCopy.Infrastructure.BrowserExtension;
using WireCopy.Infrastructure.Collections;
using WireCopy.Infrastructure.Configuration;
using WireCopy.Infrastructure.Documents;
using WireCopy.Infrastructure.Podcast;
using WireCopy.Infrastructure.Scheduling;
using WireCopy.Persistence;
using Serilog;
using Serilog.Events;

namespace WireCopy.API;

public class Program
{
    private const string DefaultUrl = "https://news.ycombinator.com";

    /// <summary>
    /// Boot timeline (workspace-ygzk3): stamp a startup phase against the origin ./run
    /// exported, so the shell's marks and the TUI's share one clock and the phases add
    /// up to the wall clock the user waits through. Off unless
    /// WIRECOPY_BOOT_TIMELINE=1. Writes to stderr, which the shell redirects to
    /// logs/shell-child-stderr-*.log — stdout belongs to the TUI's frame and must never
    /// carry anything else.
    /// </summary>
    internal static void BootMark(string label)
    {
        if (Environment.GetEnvironmentVariable("WIRECOPY_BOOT_TIMELINE") != "1")
        {
            return;
        }

        if (!double.TryParse(
                Environment.GetEnvironmentVariable("WIRECOPY_BOOT_T0"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var t0))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        Console.Error.WriteLine($"wirecopy: [boot] {label,-18} {now - t0,7:F3}s");
    }

    public static async Task<int> Main(string[] args)
    {
        // workspace-m7aml: the browser extension's native-messaging host. Chrome-family
        // browsers launch the host with the calling extension's origin as the first
        // argument; the install flow's launcher script passes "native-messaging-host".
        // Checked first: this mode owns stdout (framed protocol messages only).
        if (args.Length > 0 &&
            (args[0] == "native-messaging-host" || args[0].StartsWith("chrome-extension://", StringComparison.Ordinal)))
        {
            return await RunNativeMessagingHostAsync();
        }

        BootMark("dotnet-main");

        // No arguments: launch browse mode with default URL
        if (args.Length == 0)
        {
            return await RunBrowseAsync(new BrowseOptions());
        }

        // Handle "browse" verb and bare URL explicitly, since CommandLineParser
        // with a single verb type treats the verb name as a positional value.
        if (args.Length >= 1 && args[0].Equals("browse", StringComparison.OrdinalIgnoreCase))
        {
            var url = args.Length > 1 ? args[1] : null;
            return await RunBrowseAsync(new BrowseOptions { Url = url });
        }

        // workspace-frpl.18 (B14): unattended section-resolution debug verb (no TUI;
        // the browser itself is headful as always). Loads a URL via the same
        // unattended path scheduled runs use and prints the resolution
        // (status, match tier, items, sample link selectors) as JSON so the durability
        // gate can assert selector-tier resolution, render parity, and drift-skip.
        if (args.Length >= 1 && args[0].Equals("resolve-section", StringComparison.OrdinalIgnoreCase))
        {
            return await RunResolveSectionAsync(args);
        }

        // workspace-frpl.17 (B13): run a saved recipe to completion (the SAME gate +
        // RecipeRunPipeline + orchestrator + real publish path the scheduler/run-now use)
        // and print the finalized run's feed URL — a reliable, non-interactive e2e entry.
        if (args.Length >= 1 && args[0].Equals("run-recipe", StringComparison.OrdinalIgnoreCase))
        {
            return await RunRecipeAsync(args);
        }

        // workspace-80vp3: print a document's text as the reader would show it — one flow,
        // page furniture stripped. stdout only; nothing is written anywhere and no network is used.
        if (args.Length >= 1 && args[0].Equals("parse-document", StringComparison.OrdinalIgnoreCase))
        {
            return RunParseDocument(args);
        }

        // Single arg that looks like a URL: shortcut for browse <url>
        if (args.Length == 1 && !args[0].StartsWith('-') &&
            Uri.TryCreate(args[0], UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return await RunBrowseAsync(new BrowseOptions { Url = args[0] });
        }

        // Fall through to help/error for unrecognized arguments
        var parser = new Parser(with => with.HelpWriter = Console.Error);
        var result = parser.ParseArguments<BrowseOptions>(args);

        return await result.MapResult(
            async (BrowseOptions opts) => await RunBrowseAsync(opts),
            errs => Task.FromResult(1));
    }

    /// <summary>
    /// workspace-m7aml — native-messaging host mode. stdout carries ONLY length-prefixed
    /// protocol messages, so the real stdout stream is captured first and the Console's
    /// writer is pointed at stderr; logs go to a file under LocalAppData. The host is built
    /// but never started (no hosted services, no browser): only the database, the
    /// extractors and the article cache are used.
    /// </summary>
    private static async Task<int> RunNativeMessagingHostAsync()
    {
        var stdout = Console.OpenStandardOutput();
        var stdin = Console.OpenStandardInput();
        Console.SetOut(Console.Error);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .WriteTo.File(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WireCopy",
                    "logs",
                    "native-host-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7)
            .CreateLogger();

        try
        {
            using var host = CreateBrowseHostBuilder().Build();
            using (var scope = host.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().InitializeDatabaseAsync();
            }

            host.Services.GetRequiredService<DatabaseReadySignal>().MarkReady();

            var nativeHost = new NativeMessagingHost(
                host.Services.GetRequiredService<IReadingListCapture>(),
                BrowserExtensionPaths.ConnectionsPath(),
                ParentBrowser.Detect(),
                host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NativeMessagingHost"));
            await nativeHost.RunAsync(stdin, stdout, CancellationToken.None);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Native-messaging host failed");
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static async Task<int> RunRecipeAsync(string[] args)
    {
        Environment.SetEnvironmentVariable("npm_config_loglevel", "silent");
        var recipeName = args.Length > 1 ? args[1] : null;

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .WriteTo.File("logs/wirecopy-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7)
            .CreateLogger();

        var host = CreateBrowseHostBuilder().Build();
        try
        {
            await host.StartAsync();
            using (var scope = host.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().InitializeDatabaseAsync();
            }

            // Release the orphan sweeps now the schema exists (workspace-xpr5t).
            host.Services.GetRequiredService<DatabaseReadySignal>().MarkReady();

            host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
                .CreateLogger("BrowserVisibility")
                .LogInformation("{Resolution}", host.Services.GetRequiredService<IOptions<BrowserConfiguration>>().Value.DescribeVisibilityResolution());

            var store = host.Services.GetRequiredService<WireCopy.Application.Interfaces.Scheduling.IScheduleStore>();
            var recipes = await store.GetAllAsync();
            var recipe = recipeName is null
                ? recipes.FirstOrDefault()
                : recipes.FirstOrDefault(r => string.Equals(r.Name, recipeName, StringComparison.OrdinalIgnoreCase));
            if (recipe is null)
            {
                Console.WriteLine("RUN_RESULT:" + System.Text.Json.JsonSerializer.Serialize(new { status = "NoRecipe", recipeName }));
                return 2;
            }

            var runNow = host.Services.GetRequiredService<WireCopy.Application.Interfaces.Scheduling.IScheduleRunNow>();

            // workspace-ua0c: report the EXACT row run-now created and finalized. The
            // old code re-queried "latest unacknowledged finished run for this recipe",
            // but this host also starts SchedulerHostedService, whose startup tick writes
            // a Skipped row for a past-grace slot — and that Skipped row (later StartedAtUtc)
            // won the re-query, mis-attributing the verb's result. RunAsync now returns its
            // own run, so the Skipped row can never be reported here.
            var result = await runNow.RunAsync(recipe);
            Console.WriteLine("RUN_RESULT:" + BuildRunResultJson(result));
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("RUN_RESULT:" + System.Text.Json.JsonSerializer.Serialize(new { status = "Error", error = ex.Message }));
            return 1;
        }
        finally
        {
            try
            {
                await host.StopAsync();
            }
            catch (Exception)
            {
                // shutting down
            }

            host.Dispose();
        }
    }

    /// <summary>
    /// workspace-ua0c — builds the run-recipe verb's RUN_RESULT payload from the
    /// run-now result. Reports the fields of the EXACT run run-now created and
    /// finalized (never a re-queried "latest finished run" a concurrent scheduler
    /// Skipped row could win), or "Busy" when the generation gate was already held.
    /// Extracted so the attribution/serialization is unit-tested directly.
    /// </summary>
    internal static string BuildRunResultJson(WireCopy.Application.Interfaces.Scheduling.RunNowResult result)
    {
        var run = result.Run;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            status = result.Outcome == WireCopy.Application.Interfaces.Scheduling.RunNowOutcome.Busy
                ? "Busy"
                : run?.Status.ToString() ?? "Unknown",
            feedUrl = run?.TargetFeedUrl,
            localPath = run?.TargetLocalPath,
            itemCount = run?.ItemCount ?? 0,
            error = run?.ErrorMessage,
            steps = ParseStepOutcomes(run?.StepOutcomesJson),
        });
    }

    private static object[] ParseStepOutcomes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<object>();
        }

        try
        {
            var outcomes = System.Text.Json.JsonSerializer.Deserialize<List<WireCopy.Application.DTOs.Scheduling.RunStepOutcome>>(json)
                           ?? new();
            return outcomes.Select(o => (object)new
            {
                sectionName = o.SectionName,
                status = o.Status,
                itemUrls = o.ItemUrls,
                diagnostic = o.Diagnostic,
            }).ToArray();
        }
        catch (System.Text.Json.JsonException)
        {
            return Array.Empty<object>();
        }
    }

    private static int RunParseDocument(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: parse-document <file.pdf|file.docx|file.pptx>");
            return 2;
        }

        var result = new DocumentParser().Parse(args[1], CancellationToken.None);
        if (result.Document is not { } document)
        {
            Console.Error.WriteLine($"parse-document: {result.Failure}");
            return 1;
        }

        Console.WriteLine($"TITLE: {document.Title}");
        Console.WriteLine($"KIND: {document.Kind}  {(document.Slides ? "SLIDES" : "PAGES")}: {document.PageCount}  BLOCKS: {document.Blocks.Count}");
        Console.WriteLine();
        foreach (var block in document.Blocks)
        {
            Console.WriteLine(block.Kind == DocumentBlockKind.Heading ? "# " + block.Text : block.Text);
            Console.WriteLine();
        }

        return 0;
    }

    private static async Task<int> RunResolveSectionAsync(string[] args)
    {
        Environment.SetEnvironmentVariable("npm_config_loglevel", "silent");
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: resolve-section <url> <sectionName> [configUrlPattern]");
            return 2;
        }

        var url = args[1];
        var sectionName = args[2];
        var configUrlPattern = args.Length > 3 ? args[3] : string.Empty;

        // Information level so the durability gate can grep the log for any stray
        // analyzer invocation during a (config-cached) unattended resolution.
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .WriteTo.File("logs/wirecopy-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7)
            .CreateLogger();

        var host = CreateBrowseHostBuilder().Build();
        try
        {
            await host.StartAsync();
            using (var scope = host.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().InitializeDatabaseAsync();
            }

            // Release the orphan sweeps now the schema exists (workspace-xpr5t).
            host.Services.GetRequiredService<DatabaseReadySignal>().MarkReady();

            host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
                .CreateLogger("BrowserVisibility")
                .LogInformation("{Resolution}", host.Services.GetRequiredService<IOptions<BrowserConfiguration>>().Value.DescribeVisibilityResolution());

            var loader = host.Services.GetRequiredService<WireCopy.Application.Interfaces.Scheduling.IUnattendedSectionLoader>();
            var resolver = host.Services.GetRequiredService<WireCopy.Application.Interfaces.Scheduling.ISectionResolver>();

            var load = await loader.LoadLinksAndConfigAsync(url);
            object payload;
            if (load.Outcome != WireCopy.Application.DTOs.Scheduling.LoadOutcome.Ok || load.Config is null)
            {
                payload = new
                {
                    loadOutcome = load.Outcome.ToString(),
                    status = load.Config is null ? "NoConfig" : "LoadNotOk",
                    hasConfig = load.Config is not null,
                };
            }
            else
            {
                var domain = new Uri(url).Host;
                var step = WireCopy.Domain.ValueObjects.Scheduling.RecipeStep.Create(
                    url, domain, configUrlPattern, sectionName, required: true);
                var res = resolver.Resolve(load.Config, load.Links, step);
                var sample = load.Links
                    .Where(l => l.Type == WireCopy.Domain.Enums.Browser.LinkType.Content && !l.IsGroupHeader)
                    .Take(6)
                    .Select(l => new { url = l.Url, parentSelector = l.ParentSelector, sectionTitle = l.SectionTitle })
                    .ToList();
                payload = new
                {
                    loadOutcome = "Ok",
                    status = res.Status.ToString(),
                    tier = res.Tier?.ToString(),
                    matchCount = res.MatchCount,
                    items = res.Items.Select(i => new { url = i.Url, title = i.Title }).ToList(),
                    diagnostic = res.Diagnostic,
                    sampleContentLinks = sample,
                };
            }

            Console.WriteLine("RESOLVE_JSON:" + System.Text.Json.JsonSerializer.Serialize(payload));
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("RESOLVE_JSON:" + System.Text.Json.JsonSerializer.Serialize(new { status = "Error", error = ex.Message }));
            return 1;
        }
        finally
        {
            try
            {
                await host.StopAsync();
            }
            catch (Exception)
            {
                // shutting down
            }

            host.Dispose();
        }
    }

    private static async Task<int> RunBrowseAsync(BrowseOptions options)
    {
        // workspace-nk8a: silence Playwright's polite "BEWARE: your OS is not officially
        // supported" log line that the bundled Node driver writes via console.log on
        // unsupported platforms (ARM64 Linux, etc). The TUI uses absolute cursor
        // positioning, so any unsolicited stdout from the driver corrupts the frame.
        // The Node driver's logPolitely() suppresses output when npm_config_loglevel
        // is silent/error/warn — no functional effect on real Playwright errors,
        // which surface via exceptions.
        Environment.SetEnvironmentVariable("npm_config_loglevel", "silent");

        // workspace-lizq.2: the interactive reader exists only inside the desktop shell.
        // Without the shell's channel there is nothing to render into — refuse instead of
        // half-running a terminal reader. Unattended verbs (run-recipe/resolve-section)
        // never come through here and keep running with NullShellChannel.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(WireCopy.Infrastructure.Browser.Shell.ShellChannel.EnvVar)))
        {
            Console.Error.WriteLine("WireCopy is a desktop app — launch it with ./run");
            return 1;
        }

        // Validate browse options
        var validationErrors = options.Validate();
        if (validationErrors.Any())
        {
            foreach (var error in validationErrors)
            {
                Console.Error.WriteLine($"Error: {error}");
            }

            return 1;
        }

        // Reconfigure Serilog to file-only for browse mode (suppress console output for TUI).
        // workspace-v3pz: also fan out to the in-memory ring so `:logs` can show them.
        // workspace-80vp3: both outlets sit behind the redaction, so a line that mentions a
        // private document (its path, name, title or text) is withheld from the file AND from
        // the in-app ring, which `:logs` can export.
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .WriteTo.Sink(WireCopy.Infrastructure.Logging.PrivateDocumentRedactingSink.Around(outlets =>
            {
                outlets.File("logs/wirecopy-.log", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7);
                outlets.Sink(LogBuffer);
            }))
            .CreateLogger();

        // Pass null when no URL provided to trigger the launcher home screen
        var url = string.IsNullOrWhiteSpace(options.Url) ? null : options.Url;

        // Create a minimal host for browser services
        BootMark("host-build");
        var host = CreateBrowseHostBuilder().Build();

        try
        {
            // workspace-5wkwq: the EF first-use model build plus MigrateAsync is the single
            // largest item in the .NET boot (358–770ms across nine real macOS boots, median
            // ~426ms) and it ran STRICTLY AFTER host.StartAsync, so the launcher waited on a
            // migration that is almost always a no-op. Start it FIRST and let the hosted
            // services start alongside it. Nothing is weakened: PodcastJobLifecycleService
            // and ScheduledRunLifecycleService already queried the database concurrently
            // with this migration, so serialising it was never what protected them — and it
            // is still fully awaited below, before any TUI code can touch the database.
            var dbReady = Task.Run(async () =>
            {
                try
                {
                    using var scope = host.Services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<AppDbContext>().InitializeDatabaseAsync();
                }
                finally
                {
                    // Release the orphan sweeps, whether the migration succeeded or threw
                    // (workspace-xpr5t). They wait for this so a first run does not log
                    // SQLite "no such table" errors against a schema that is still being
                    // created; on failure they proceed and report it themselves, which is
                    // exactly the behaviour that existed before the wait.
                    host.Services.GetRequiredService<DatabaseReadySignal>().MarkReady();
                }
            });

            // Start the host so registered IHostedService implementations
            // (cookie warmup, podcast output-folder purge) actually run.
            await host.StartAsync();
            BootMark("host-started");

            await dbReady;
            BootMark("db-ready");

            // No startup warmup: the browser is always headful (never-headless law), and a
            // headed warmup here would pop a visible Chrome window before the user navigates
            // anywhere. The browser launches lazily on first use instead (workspace-9k27.10 —
            // this preserves the pre-cleanup behavior, where the old (always-false) warmup gate
            // never fired).
            host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
                .CreateLogger("BrowserVisibility")
                .LogInformation("{Resolution}", host.Services.GetRequiredService<IOptions<BrowserConfiguration>>().Value.DescribeVisibilityResolution());

            var browser = host.Services.GetRequiredService<IBrowserService>();
            BootMark("tui-run");
            await browser.RunAsync(url);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error in browser mode");
            return 1;
        }
        finally
        {
            try
            {
                await host.StopAsync();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error stopping host during cleanup");
            }

            host.Dispose();
            await Log.CloseAndFlushAsync();
        }
    }

    /// <summary>
    /// workspace-frpl.19 (B15) — host shutdown grace for the in-process scheduler.
    /// On Ctrl+C / host StopAsync, the BackgroundService stoppingToken is cancelled
    /// and the host waits at most this long for <see cref="WireCopy.Infrastructure.Scheduling.SchedulerHostedService"/>
    /// to unwind. That is enough for an in-flight scheduled run to observe the linked
    /// token, abort TTS/publish, finalize its ScheduledRun row to Interrupted (NOT
    /// leave it Running for the next-startup orphan sweep), and release the B0
    /// generation gate. It is deliberately a CANCELLATION budget, not a
    /// run-to-completion budget (a full generation can take minutes; we cancel, we
    /// don't wait it out). The startup-only OutputFolderPurgeStartupService never
    /// runs on shutdown, so a just-finished artifact is never purged out from under
    /// a published feed on the way down.
    /// </summary>
    internal static readonly TimeSpan SchedulerShutdownTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// workspace-v3pz: the single in-memory log ring shared between Serilog
    /// (<c>WriteTo.Sink</c>) and DI (<see cref="ILogBuffer"/>), so the in-app
    /// <c>:logs</c> viewer shows exactly what was logged this session.
    /// </summary>
    internal static readonly WireCopy.Infrastructure.Logging.RingBufferLogSink LogBuffer = new(2000);

    internal static IHostBuilder CreateBrowseHostBuilder() =>
        Host.CreateDefaultBuilder()
            .UseSerilog()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((context, config) =>
            {
                var basePath = AppContext.BaseDirectory;
                config.SetBasePath(basePath);
                config.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);

                // Re-add environment variables AFTER the JSON file so env vars win.
                // Host.CreateDefaultBuilder adds env vars before our ConfigureAppConfiguration
                // callback runs, so without this the JSON file would override env vars
                // (e.g. Browser__Headless=true would be ignored).
                config.AddEnvironmentVariables();
            })
            .ConfigureServices((context, services) =>
            {
                services.AddTerminalBrowser();
                services.AddSingleton<ILogBuffer>(LogBuffer); // workspace-v3pz
                services.AddPersistence();
                services.AddCollections();
                services.AddBookmarks();
                services.AddPodcast();
                services.AddBrowserExtensionSupport(); // workspace-m7aml
                services.AddScheduling();

                // workspace-frpl.19 (B15): give the scheduler time to cancel an
                // in-flight run gracefully (finalize Interrupted + release the gate)
                // on host shutdown instead of being abandoned mid-generation.
                services.Configure<HostOptions>(o => o.ShutdownTimeout = SchedulerShutdownTimeout);
            });
}
