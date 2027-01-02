using Microsoft.Playwright;
using static FeatureFlow.Console.Tests.FakeEngine.ActivityEntry;
using static Microsoft.Playwright.Assertions;

namespace FeatureFlow.Console.Tests;

/// <summary>
/// The top of an agent step's Overview: the summary its agent reported, for the execution in view; and while the agent
/// works, what it is doing, when it was last active and the model requests failing in a row.
/// </summary>
public sealed class AgentReportTests(BrowserFixture browser) : BrowserTest(browser)
{
    const string Step = FakeEngine.AgentStep;

    ILocator Middle => Page.GetByRole(AriaRole.Region, new() { Name = "Selected" });

    ILocator Agent => Middle.GetByRole(AriaRole.Region, new() { Name = "Agent", Exact = true });

    async Task OpenOverviewAsync(string runId)
    {
        await OpenAsync($"#/runs/{runId}/steps/{runId}/{Step}");
        await Middle.GetByRole(AriaRole.Tab, new() { Name = "Overview" }).ClickAsync();
    }

    [Fact]
    public async Task A_finished_agents_summary_is_first_in_overview_for_the_execution_in_view()
    {
        await Engine.AgentStepAsync("run-1", executions: 3, running: false);
        await Engine.ReportAsync("run-1", Step, 1, 1, "", accepted: false);
        await Engine.ReportAsync("run-1", Step, 1, 2, "Planned **one** requirement.");
        await Engine.ReportAsync("run-1", Step, 3, 1, "Planned two requirements.");
        await OpenOverviewAsync("run-1");

        await Expect(Agent).ToContainTextAsync("Planned two requirements.");
        Assert.True(await Agent.EvaluateAsync<bool>("e => e === e.parentElement.firstElementChild"), "the summary should come first in the tab");

        var picker = Agent.GetByLabel("Execution");
        await picker.SelectOptionAsync("1");
        await Expect(Agent.Locator(".ff-md strong")).ToHaveTextAsync("one");
        await Expect(Agent).Not.ToContainTextAsync("Planned two requirements.");
        await picker.SelectOptionAsync("2");
        await Expect(Agent).ToContainTextAsync("Execution 2 ended with no summary from the agent.");
    }

    [Fact]
    public async Task A_working_agents_latest_activity_and_its_age_change_without_a_reload()
    {
        await Engine.AgentStepAsync("run-1");
        await Engine.ActivityAsync("run-1", Step, 1, 1, ToolStarted("c1", "Read", "", """{"file_path":"src/Widgets.cs"}"""));
        await OpenOverviewAsync("run-1");
        await Expect(Agent).ToContainTextAsync("Running Read: src/Widgets.cs · last active just now");

        await Engine.ActivityAsync("run-1", Step, 1, 1, ToolFinished("c1", "class Widgets;"), Said("Now planning.\n\nMore."));
        await Expect(Agent).ToContainTextAsync("Said: Now planning. · last active just now");

        // Nothing more happens: the age alone moves on.
        await Page.Clock.InstallAsync(new() { TimeDate = DateTime.UtcNow });
        await Page.ReloadAsync();
        await LiveAsync();
        await Middle.GetByRole(AriaRole.Tab, new() { Name = "Overview" }).ClickAsync();
        await Expect(Agent).ToContainTextAsync("last active just now");
        await Page.Clock.FastForwardAsync(180_000);
        await Expect(Agent).ToContainTextAsync("last active 3 minutes ago");

        // It reports and ends: its summary takes the line's place.
        await Engine.ReportAsync("run-1", Step, 1, 1, "Planned it.");
        await Engine.TraceAsync("run-1", "completed", Step, "planned");
        await Page.Clock.FastForwardAsync(5_000);
        await Expect(Agent).ToHaveTextAsync("Planned it.");
    }

    [Fact]
    public async Task Failing_model_requests_show_while_they_fail_and_go_once_one_succeeds()
    {
        await Engine.AgentStepAsync("run-1");
        await Engine.ActivityAsync("run-1", Step, 1, 1, Said("Looking."));
        await OpenOverviewAsync("run-1");
        await Expect(Agent).ToContainTextAsync("Said: Looking.");
        await Expect(Agent).Not.ToContainTextAsync("failing");

        await Engine.ModelRequestAsync("run-1", Step, 1, "the model answered 500 Internal Server Error");
        await Engine.ModelRequestAsync("run-1", Step, 1, "the model answered 429 Too Many Requests");
        await Expect(Agent).ToContainTextAsync("Model requests are failing: 2 in a row. Latest error: the model answered 429 Too Many Requests.");

        await Engine.ModelRequestAsync("run-1", Step, 1);
        await Expect(Agent).Not.ToContainTextAsync("failing");
        await Expect(Agent).ToContainTextAsync("Said: Looking.");
    }

    /// <summary>Not a check: screenshots of a working, a failing and a finished agent's Overview, to <c>FF_SCREENS</c>.</summary>
    [Fact(Explicit = true)]
    public async Task Screenshots_of_the_agents_report()
    {
        await Engine.AgentStepAsync("run-live", executions: 2);
        await Engine.ActivityAsync("run-live", Step, 2, 1, ToolStarted("c1", "Bash", "Run the unit tests"));
        await Engine.AgentStepAsync("run-done", executions: 2, running: false);
        await Engine.ReportAsync("run-done", Step, 2, 1,
            "Planned **two requirements**: listing the invoices and a CSV export.\n\n- The controller has no export today.\n- I did not look at the page in a browser.");
        await OpenOverviewAsync("run-live");
        await Page.SetViewportSizeAsync(1440, 900);
        await ShotAsync("agent-working");
        for (var i = 0; i < 3; i++)
            await Engine.ModelRequestAsync("run-live", Step, 2, "the engine refused the step's own token");
        await Expect(Agent).ToContainTextAsync("3 in a row");
        await ShotAsync("agent-failing");
        await GoAsync($"#/runs/run-done/steps/run-done/{Step}");
        await Expect(Agent).ToContainTextAsync("two requirements");
        await ShotAsync("agent-finished");
    }

    async Task ShotAsync(string name)
    {
        var folder = Environment.GetEnvironmentVariable("FF_SCREENS") ?? Path.Combine(Path.GetTempPath(), "ff-screens");
        await Agent.ScrollIntoViewIfNeededAsync();
        await Page.ScreenshotAsync(new() { Path = Path.Combine(folder, $"{name}.png") });
    }
}
