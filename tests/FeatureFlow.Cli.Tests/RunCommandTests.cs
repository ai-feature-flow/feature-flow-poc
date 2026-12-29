using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Cli;

namespace FeatureFlow.Cli.Tests;

/// <summary><c>ff run override --change name=@file</c> (LOG 406), <c>ff run plan</c> and the token of <c>ff run</c> and <c>ff session</c>, against a fake API that keeps what it is sent.</summary>
public sealed class RunCommandTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-cli-run-" + Guid.NewGuid().ToString("N"));
    readonly HttpListener listener = new();
    readonly List<(string Method, string Path, string Body, string? Authorization)> received = [];
    readonly string address;

    public RunCommandTests()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "token"), "right");
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            address = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        }

        listener.Prefixes.Add(address);
        listener.Start();
        _ = ServeAsync();
    }

    public void Dispose()
    {
        listener.Close();
        Directory.Delete(folder, recursive: true);
    }

    async Task ServeAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var path = context.Request.Url!.AbsolutePath;
            lock (received)
                received.Add((context.Request.HttpMethod, path, reader.ReadToEnd(), context.Request.Headers["Authorization"]));
            if (path == "/runs/r0/plan")
            {
                // A run with no plan revision yet (LOG 493).
                context.Response.StatusCode = 204;
                context.Response.Close();
                continue;
            }

            if (path.StartsWith("/runs/locked", StringComparison.Ordinal))
                context.Response.StatusCode = 401;
            object reply = context.Response.StatusCode == 401 ? new ErrorResponse("unauthenticated")
                : path.EndsWith("/sessions", StringComparison.Ordinal) ? new SessionList([])
                : path.EndsWith("/plan", StringComparison.Ordinal)
                ? new PlanView("r1", 2, "std:templates/ticket_delivery", "Template ticket_delivery (level ticket)\n", [])
                : path == "/runs" ? new StartRunResponse("r1")
                : new OverrideResponse("o1", "applied: plan revision 2");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, reply.GetType(), ApiJson.Options);
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
    }

    Task<(int Exit, string Output, string Error)> RunAsync(params string[] args) => CliAsync(["run", .. args, "--token-file", Path.Combine(folder, "token")]);

    async Task<(int Exit, string Output, string Error)> CliAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await Task.Run(() => CliApp.Run([.. args, "--api", address], output, error));
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task A_change_given_as_at_file_sends_the_files_text_and_at_at_a_literal_at()
    {
        var patch = Path.Combine(folder, "patch.yaml");
        const string text = "api_version: feature-flow/v1\nkind: patch\nbase_revision: 1\nchanges: []\n";
        await File.WriteAllTextAsync(patch, text, TestContext.Current.CancellationToken);

        var (exit, output, error) = await RunAsync("override", "r1", "amend", "--reason", "add a step", "--change", $"patch=@{patch}", "--change", "note=@@team");

        Assert.True(exit == 0, error);
        Assert.Equal("applied: plan revision 2", output.Trim());
        var sent = JsonSerializer.Deserialize<OverrideRequest>(Assert.Single(received).Body, ApiJson.Options)!;
        Assert.Equal(new Dictionary<string, string> { ["patch"] = text, ["note"] = "@team" }, sent.Change);
    }

    [Fact]
    public async Task Grant_and_withdraw_send_the_person_role_and_reason_and_need_a_reason()
    {
        var (granted, _, grantError) = await RunAsync("grant", "r1", "bob", "approver", "--reason", "ann is away");
        var (withdrawn, _, withdrawError) = await RunAsync("withdraw", "r1", "bob", "approver", "--reason", "ann is back");
        var (unexplained, _, _) = await RunAsync("grant", "r1", "bob", "approver");

        Assert.True((granted, withdrawn) == (0, 0), grantError + withdrawError);
        Assert.Equal(2, unexplained);
        Assert.Equal([new GrantRequest("bob", "approver", "ann is away"), new GrantRequest("bob", "approver", "ann is back", true)],
            received.Select(r => JsonSerializer.Deserialize<GrantRequest>(r.Body, ApiJson.Options)!));
    }

    [Fact]
    public async Task A_change_naming_a_missing_file_is_a_usage_error_and_nothing_is_sent()
    {
        var (exit, _, error) = await RunAsync("override", "r1", "amend", "--reason", "add a step", "--change", $"patch=@{Path.Combine(folder, "absent.yaml")}");

        Assert.Equal(2, exit);
        Assert.Contains("there is no file", error);
        Assert.Empty(received);
    }

    [Fact]
    public async Task Start_accepts_an_unprotected_repository_only_when_told_to()
    {
        var (plain, _, plainError) = await RunAsync("start", "std:templates/ticket_delivery", "--repo", "acme/api");
        var (accepting, _, acceptingError) = await RunAsync("start", "std:templates/ticket_delivery", "--accept-unprotected", "--repo", "acme/api");

        Assert.True((plain, accepting) == (0, 0), plainError + acceptingError);
        var sent = received.Select(r => JsonSerializer.Deserialize<StartRunRequest>(r.Body, ApiJson.Options)!).ToList();
        Assert.Equal([false, true], sent.Select(s => s.AcceptUnprotected));
        Assert.All(sent, s => Assert.Equal(["acme/api"], s.Repositories!));
    }

    [Fact]
    public async Task Start_asks_a_person_to_approve_every_plan_only_when_told_to()
    {
        var (plain, _, plainError) = await RunAsync("start", "std:templates/ticket_delivery");
        var (approving, _, approvingError) = await RunAsync("start", "std:templates/ticket_delivery", "--approve-plans");

        Assert.True((plain, approving) == (0, 0), plainError + approvingError);
        Assert.Equal([false, true], received.Select(r => JsonSerializer.Deserialize<StartRunRequest>(r.Body, ApiJson.Options)!.ApprovePlans));
    }

    [Fact]
    public async Task Plan_prints_the_current_revision_and_its_readable_form()
    {
        var (exit, output, _) = await RunAsync("plan", "r1");

        Assert.Equal(0, exit);
        Assert.Equal("revision 2 of std:templates/ticket_delivery\nTemplate ticket_delivery (level ticket)\n", output.ReplaceLineEndings("\n"));
        Assert.Equal(("GET", "/runs/r1/plan"), (received.Single().Method, received.Single().Path));
    }

    [Fact]
    public async Task Plan_says_when_the_run_has_no_revision_yet()
    {
        var (exit, output, error) = await RunAsync("plan", "r0");

        Assert.Equal((0, "run r0 has recorded no plan revision yet\n", ""), (exit, output.ReplaceLineEndings("\n"), error));
    }

    [Theory]
    [InlineData("run", "plan", "r1")]
    [InlineData("session", "list", "r1")]
    public async Task A_token_is_sent_only_when_one_is_given(params string[] command)
    {
        Environment.SetEnvironmentVariable("FF_API_TOKEN", null);

        var (without, _, error) = await CliAsync(command);
        var (with, _, _) = await CliAsync([.. command, "--token-file", Path.Combine(folder, "token")]);

        Assert.True(without == 0, error);
        Assert.Equal(0, with);
        Assert.Equal([null, "Bearer right"], received.Select(r => r.Authorization));
    }

    [Theory]
    [InlineData(2, "run", "plan", "locked")]
    [InlineData(2, "run", "wait", "locked")]
    [InlineData(1, "session", "list", "locked")]
    public async Task An_api_that_needs_a_token_refuses_at_once_and_the_error_says_how_to_give_one(int expected, params string[] command)
    {
        Environment.SetEnvironmentVariable("FF_API_TOKEN", null);

        var (exit, _, error) = await CliAsync(command);

        Assert.Equal((expected, "401: unauthenticated (give --token-file <file> or set FF_API_TOKEN)"), (exit, error.Trim()));
        Assert.Single(received);
    }

    [Theory]
    [InlineData("run", "plan", "r1")]
    [InlineData("session", "list", "r1")]
    public async Task A_token_file_that_is_missing_is_a_usage_error_and_nothing_is_sent(params string[] command)
    {
        var (exit, _, error) = await CliAsync([.. command, "--token-file", Path.Combine(folder, "absent")]);

        Assert.Equal(2, exit);
        Assert.Contains("absent", error);
        Assert.Empty(received);
    }
}
