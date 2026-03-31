// Repro: Double-task issue when tool returns McpTask explicitly
//
// Expected: Tool creates its own task via IMcpTaskStore, returns McpTask.
//           SDK returns that task directly to the client.
// Actual:   SDK creates a SECOND task wrapping the tool invocation,
//           ignoring the McpTask the tool returned. Client sees the
//           SDK-created task, and the tool-created task is orphaned.

using System.ComponentModel;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// ─── Server setup ───

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");

var taskStore = new InMemoryMcpTaskStore();

builder.Services.AddSingleton<IMcpTaskStore>(taskStore);
builder.Services.AddMcpServer(options =>
{
    options.TaskStore = taskStore;
    options.ServerInfo = new() { Name = "ReproServer", Version = "1.0.0" };
})
.WithHttpTransport()
.WithTools<MyTools>();

var app = builder.Build();
app.MapMcp();
await app.StartAsync();

// Get the dynamically assigned address
var server = app.Services.GetRequiredService<IServer>();
var addressFeature = server.Features.Get<IServerAddressesFeature>()!;
var serverUrl = addressFeature.Addresses.First();

// ─── Client setup ───

using var httpClient = new HttpClient();
await using var transport = new HttpClientTransport(
    new HttpClientTransportOptions
    {
        Endpoint = new Uri(serverUrl),
        TransportMode = HttpTransportMode.StreamableHttp,
    },
    httpClient);

await using var client = await McpClient.CreateAsync(transport);

// ─── Call the tool as a task (task-augmented request) ───

Console.WriteLine("Calling tool with task metadata (task-augmented request)...");
Console.WriteLine();

var returnedTask = await client.CallToolAsTaskAsync(
    "create_my_own_task",
    new Dictionary<string, object?> { ["label"] = "test-job" });

Console.WriteLine($"Task returned to client:  ID = {returnedTask.TaskId}");
Console.WriteLine($"  Status = {returnedTask.Status}");
Console.WriteLine();

// Give background work a moment to settle
await Task.Delay(500);

// ─── List all tasks in the store ───

var allTasks = await client.ListTasksAsync();
Console.WriteLine($"Total tasks in store: {allTasks.Count}");
foreach (var t in allTasks)
{
    Console.WriteLine($"  Task ID = {t.TaskId}, Status = {t.Status}");
}
Console.WriteLine();

// ─── Verdict ───

if (allTasks.Count > 1)
{
    Console.WriteLine("BUG CONFIRMED: Double-task issue.");
    Console.WriteLine($"  Expected 1 task (tool-created), found {allTasks.Count}.");
    Console.WriteLine();
    Console.WriteLine($"  Client received task:    {returnedTask.TaskId} (SDK-created)");
    var orphaned = allTasks.FirstOrDefault(t => t.TaskId != returnedTask.TaskId);
    if (orphaned is not null)
    {
        Console.WriteLine($"  Tool actually created:   {orphaned.TaskId} (orphaned)");
    }
}
else if (allTasks.Count == 1)
{
    Console.WriteLine("Only 1 task found. Checking if IDs match...");
    if (allTasks[0].TaskId == returnedTask.TaskId)
        Console.WriteLine("OK: The single task matches what the client received.");
    else
        Console.WriteLine("MISMATCH: The single task has a different ID than what the client received.");
}
else
{
    Console.WriteLine("UNEXPECTED: No tasks found.");
}

await app.StopAsync();

// ─── Tool that explicitly creates and returns its own McpTask ───
// (Pattern from docs/concepts/tasks/tasks.md)

[McpServerToolType]
public class MyTools(IMcpTaskStore taskStore)
{
    [McpServerTool]
    [Description("Creates a task explicitly and returns it.")]
    public async Task<McpTask> CreateMyOwnTask(
        [Description("A label for the job")] string label,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken)
    {
        // Tool creates its own task in the store
        var task = await taskStore.CreateTaskAsync(
            new McpTaskMetadata { TimeToLive = TimeSpan.FromMinutes(5) },
            context.JsonRpcRequest.Id!,
            context.JsonRpcRequest,
            context.Server.SessionId,
            cancellationToken);

        Console.WriteLine($"Tool created task:          ID = {task.TaskId}");

        // Per the docs: "When a tool returns McpTask, the SDK bypasses automatic
        // task wrapping and returns the task directly to the client."
        return task;
    }
}