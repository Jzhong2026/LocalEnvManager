using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Caliburn.Micro;
using LocalEnvManager.Mcp.Contracts;
using LocalEnvManager.Messages;
using LocalEnvManager.Models;
using LocalEnvManager.Services;
using LocalEnvManager.Services.Mcp;
using Xunit;

namespace LocalEnvManager.Tests;

public sealed class McpCommandServerTests : IDisposable
{
    private readonly string _directory;
    private readonly string _endpointPath;

    public McpCommandServerTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "lem-mcp-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _endpointPath = Path.Combine(_directory, McpCommandProtocol.EndpointFileName);
    }

    [Fact]
    public async Task ListProjectsRoundTripsOverLoopbackEndpoint()
    {
		const string headline = "Alpha completed with exit code 0.";
		var output = new string('x', 5000);
		var fullMessage = $"{headline}\r\nCommand: dotnet publish\r\n{output}";
        var category = new ProjectCategory { Name = "Demo" };
        category.Projects.Add(new ManagedProject
        {
            Name = "Alpha",
            DeploymentMode = DeploymentMode.DotNetPublish,
			SourcePath = @"D:\Source\Alpha",
			LastRunState = ExecutionState.Success,
			LastExecutionMessage = fullMessage,
			LatestLogSnippet = output
        });
        category.Projects.Add(new ManagedProject
        {
            Name = "Beta",
            DeploymentMode = DeploymentMode.Uvicorn,
			SourcePath = @"D:\Source\Beta",
			HasRunningProcess = true,
			LastRunState = ExecutionState.Success,
			LastExecutionMessage = new string('a', 158) + "🌱 is running"
        });
		category.Projects.Add(new ManagedProject
		{
			Name = "Gamma",
			LastRunState = ExecutionState.Failed,
			LastExecutionMessage = "Build completed.\nBackup sync failed."
		});

        var server = new McpCommandServer(
            new FakeCatalog(category), new EventAggregator(), new FakeLogger(), _endpointPath);
        server.Start();
        try
        {
            var endpoint = JsonSerializer.Deserialize<McpEndpointInfo>(
                await File.ReadAllTextAsync(_endpointPath), McpCommandProtocol.Json);
            Assert.NotNull(endpoint);

            var response = await SendAsync(
                endpoint!.Port,
                new McpCommandRequest("1", McpCommandProtocol.ListProjects, Token: endpoint.Token));

            Assert.True(response.Ok, response.Error);
			var list = response.Result!.Value;
			string[] fields = ["category", "deploymentMode", "hasRunningProcess", "id", "lastMessage", "name", "state"];
			Assert.All(list.EnumerateArray(), row =>
				Assert.Equal(fields, row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
			var projects = list.Deserialize<ProjectListItem[]>(McpCommandProtocol.Json)!;
			Assert.Equal(3, projects.Length);
			Assert.Equal(new ProjectListItem(1, "Alpha", "Demo", "dotnet publish", "Success", false, headline), projects[0]);
			Assert.Equal(new ProjectListItem(2, "Beta", "Demo", "uvicorn", "Success", true, new string('a', 158) + "…"), projects[1]);
			Assert.Equal("Failed", projects[2].State);
			Assert.Contains("get_project_status", projects[2].LastMessage);
			Assert.DoesNotContain(output, list.GetRawText());

			var reference = new ProjectRef(Id: projects[0].Id);
			var status = await SendAsync(endpoint.Port, new McpCommandRequest("2", McpCommandProtocol.GetProjectStatus,
				JsonSerializer.SerializeToElement(reference, McpCommandProtocol.Json), endpoint.Token));
			Assert.True(status.Ok, status.Error);
			var detail = status.Result!.Value.Deserialize<ProjectSummary>(McpCommandProtocol.Json)!;
			Assert.Equal(@"D:\Source\Alpha", detail.SourcePath);
			Assert.Equal(fullMessage, detail.LastMessage);
			Assert.Equal(output, detail.LatestLogSnippet);

			await server.HandleAsync(new ConsoleLineMessage(projects[0].Id, output), CancellationToken.None);
			var logs = await SendAsync(endpoint.Port, new McpCommandRequest("3", McpCommandProtocol.GetProjectLogs,
				JsonSerializer.SerializeToElement(new ProjectLogsParams(reference, 1), McpCommandProtocol.Json), endpoint.Token));
			Assert.True(logs.Ok, logs.Error);
			var log = Assert.Single(logs.Result!.Value.Deserialize<ProjectLogsResult>(McpCommandProtocol.Json)!.Lines);
			Assert.Equal(output, log.Text);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task RequestsWithWrongTokenAreRejected()
    {
        var category = new ProjectCategory { Name = "Demo" };
        var server = new McpCommandServer(
            new FakeCatalog(category), new EventAggregator(), new FakeLogger(), _endpointPath);
        server.Start();
        try
        {
            var endpoint = JsonSerializer.Deserialize<McpEndpointInfo>(
                await File.ReadAllTextAsync(_endpointPath), McpCommandProtocol.Json);

            var response = await SendAsync(
                endpoint!.Port,
                new McpCommandRequest("1", McpCommandProtocol.ListProjects, Token: "wrong-token"));

            Assert.False(response.Ok);
            Assert.Equal("Unauthorized.", response.Error);
        }
        finally
        {
            server.Stop();
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    private static async Task<McpCommandResponse> SendAsync(int port, McpCommandRequest request)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);

        await using var stream = client.GetStream();
        using var reader = new StreamReader(
            stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(
            stream, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        await writer.WriteLineAsync(JsonSerializer.Serialize(request, McpCommandProtocol.Json));
        var line = await reader.ReadLineAsync(timeout.Token);
        Assert.NotNull(line);

        return JsonSerializer.Deserialize<McpCommandResponse>(line, McpCommandProtocol.Json)
            ?? throw new InvalidOperationException("Invalid response.");
    }

    private sealed class FakeCatalog : IProjectCatalog
    {
        private readonly Dictionary<ManagedProject, int> _ids = new();

        public FakeCatalog(ProjectCategory category)
        {
            Categories = new BindableCollection<ProjectCategory> { category };
            Projects = new BindableCollection<ManagedProject>(category.Projects);
            var id = 1;
            foreach (var project in Projects)
            {
                _ids[project] = id++;
            }
        }

        public BindableCollection<ProjectCategory> Categories { get; }
        public BindableCollection<ManagedProject> Projects { get; }

        public int GetProjectId(ManagedProject? project)
            => project is not null && _ids.TryGetValue(project, out var id) ? id : 0;

        public ManagedProject? FindById(int projectId)
            => _ids.FirstOrDefault(pair => pair.Value == projectId).Key;

        public void FlushPendingSave() { }
    }

    private sealed class FakeLogger : IRuntimeLogger
    {
        public string LogFilePath => string.Empty;
        public void Append(LogEntry.LogLevel level, string message) { }
        public IProgress<string> Tee(IProgress<string>? inner) => inner ?? new Progress<string>();
    }
}
