# Durable MCP Tasks on Azure App Service (.NET)

A complete .NET sample demonstrating a **durable** implementation of the Model Context Protocol
(MCP) [Tasks extension](https://modelcontextprotocol.io) (SEP-2663, protocol version
`2026-07-28`), hosted on **Azure App Service**, with real cross-instance durability:

- **Azure Table Storage** holds all task state (status, progress, input requests, results) — any
  App Service instance can serve `tasks/get`, `tasks/update`, or `tasks/cancel` for a task another
  instance created.
- **Azure Service Bus** provides retryable, at-least-once queued dispatch of the actual tool
  execution — a task survives an App Service instance recycle, scale-out event, or deployment
  swap because the *work item*, not just its result, lives outside the process.

This is deliberately **not** the MCP C# SDK's stock `WithTasks()` dispatch path. See
["Why not the stock `WithTasks()` dispatch"](#why-not-the-stock-withtasks-dispatch) below for why
that matters and exactly what this sample replaces.

> **Status placeholders**: this README intentionally contains no real subscription IDs, tenant
> IDs, resource names, hostnames, or deployment output values. Every example below uses obvious
> placeholders (`<...>`). See [Public content policy](#public-content-policy).

## Table of contents

- [Architecture](#architecture)
- [Why not the stock `WithTasks()` dispatch](#why-not-the-stock-withtasks-dispatch)
- [Known SDK gap: cross-instance `input_required` resolution](#known-sdk-gap-cross-instance-input_required-resolution)
- [Protocol features implemented](#protocol-features-implemented)
- [Project layout](#project-layout)
- [Local development](#local-development)
- [Testing](#testing)
- [Deployment (azd)](#deployment-azd)
- [Choice matrix: App Service vs. Durable Functions vs. Container Apps/Jobs](#choice-matrix-app-service-vs-durable-functions-vs-container-appsjobs)
- [Public content policy](#public-content-policy)

## Architecture

```mermaid
flowchart LR
    subgraph Clients
        C1[MCP Client A]
        C2["MCP Client B (reconnect)"]
    end

    subgraph AppService["Azure App Service (N instances, clientAffinityEnabled=false)"]
        I1["Instance 1: HTTP transport + tasks/get,update,cancel handlers + Service Bus worker"]
        I2["Instance 2: HTTP transport + tasks/get,update,cancel handlers + Service Bus worker"]
    end

    Table[("Azure Table Storage\n(task state: status, progress,\ninput_required, result, TTL)")]
    SB[["Azure Service Bus queue\n(duplicate detection, maxDeliveryCount, DLQ)"]]
    AI[Application Insights]

    C1 -- "tools/call (task-capable)" --> I1
    I1 -- create task row --> Table
    I1 -- enqueue work item --> SB
    SB -- deliver --> I2
    I2 -- execute tool, report progress --> Table
    C2 -- "tasks/get / tasks/update / tasks/cancel" --> I2
    I2 <-- read/write task row --> Table
    I1 --> AI
    I2 --> AI
```

Key properties this diagram is meant to convey:

1. **Dispatch and execution are decoupled from the HTTP connection.** The instance that accepts
   `tools/call` is not necessarily the instance that executes the tool or the instance that later
   answers `tasks/get`. Task state lives in Table Storage; work lives in a Service Bus queue.
2. **No client affinity.** `clientAffinityEnabled=false` on the App Service, combined with a
   [stateless HTTP transport](https://github.com/modelcontextprotocol/csharp-sdk) configuration
   (`WithHttpTransport(o => o.Stateless = true)`), means any instance can serve any request for a
   given task — this is what makes `tasks/get` from a *different* connection (or after a scale
   event) actually work, and is exercised directly by the disconnect/reconnect scenario in the
   [client harness](#local-development).
3. **Managed identity everywhere.** In Azure, the App Service authenticates to both Table Storage
   and Service Bus using its system-assigned managed identity via `DefaultAzureCredential` — no
   connection strings or shared keys are provisioned in Azure (`allowSharedKeyAccess: false` on
   the storage account, `disableLocalAuth: true` on the Service Bus namespace). Locally, Azurite
   and a real/emulated Service Bus connection string are used instead (see
   [Local development](#local-development)).

## Why not the stock `WithTasks()` dispatch

The MCP C# SDK's `ModelContextProtocol.Extensions.Tasks` package ships a `WithTasks(store,
configure)` builder extension that *can* auto-dispatch long-running tool calls for you. Inspecting
the actual shipped `2.1.0` package (via decompilation, since some of the relevant dispatch/opt-in
logic is `internal`) shows that its automatic dispatch path schedules the tool body with
**in-process `Task.Run`**. That means:

- If the App Service instance that accepted the call recycles, scales in, or crashes before the
  `Task.Run` continuation finishes, **the work is silently lost** — there is nothing external that
  knows it needs to be retried.
- A different instance cannot pick up execution of a task another instance started; only the
  originating process's `Task.Run` continuation ever runs it.
- Retries, dead-lettering, and duplicate-delivery protection do not exist for this path — there is
  no queue.

This is a perfectly reasonable default for a single-process host, but it does **not** meet this
sample's "real durability" bar for a multi-instance App Service deployment. Rather than build a
misleading demo that merely reports task status durably while silently losing the underlying work
on scale-in, this sample:

- Registers a **custom `CallToolWithAlternateFilters` entry**
  (`WithDurableTaskDispatch()` in
  [`Tasks/DurableTaskCallToolFilter.cs`](src/McpTasksApp.Server/Tasks/DurableTaskCallToolFilter.cs))
  *before* `.WithTasks(...)`, so it runs outermost in the filter chain.
- That filter intercepts calls to tools implementing this sample's own `IDurableTool` marker
  interface from clients that opted into the Tasks extension, and durably hands them off by
  writing a task row to Table Storage and **enqueuing a Service Bus message** — never a
  `Task.Run`.
- `.WithTasks(...)` itself is still used, but only for **capability advertisement** and its
  `tasks/get`, `tasks/update`, and `tasks/cancel` request handlers, which read/write through the
  same `IMcpTaskStore` (`AzureTableMcpTaskStore`). Its own dispatch path is neutralized via
  `ExecutionModeSelector = _ => McpTaskExecutionMode.Synchronous`, so it never gets a chance to run
  the in-process path — if the outer filter didn't intercept a call (e.g. the client didn't opt
  into Tasks), it always falls through to a normal synchronous `tools/call` response instead
  (see [Protocol features implemented](#protocol-features-implemented) — synchronous fallback).
- A dedicated [`ServiceBusTaskWorker`](src/McpTasksApp.Server/Tasks/ServiceBusTaskWorker.cs)
  background service (running in *every* App Service instance) receives queued work items and
  executes the tool, updating the same Table Storage row as it goes. Because the queue — not any
  particular process's memory — is the source of truth for "this work still needs to run,"
  execution genuinely survives an instance recycling mid-task: Service Bus redelivers the message
  to whichever instance is available, respecting `maxDeliveryCount` and dead-lettering.

`.WithTasks(store, configure)` also has **no DI-deferred overload** (confirmed by decompiling the
package) — it needs a live `IMcpTaskStore` instance at pipeline-build time, before the DI container
is fully built. Because `AzureTableMcpTaskStore` is fully stateless (every operation is a direct
Table Storage read/write; it holds no in-memory state), `Program.cs` constructs a second,
functionally-identical instance backed by the exact same Azure Table just for this call
(logged via `NullLogger` to avoid duplicate log volume — all operationally interesting logging
flows through the DI-resolved singleton used by the dispatch filter and the worker).

## Known SDK gap: cross-instance `input_required` resolution

The stock SDK's `IMcpTaskStore.InputResponseReceived` mechanism (used to resolve a `tasks/update`
call carrying `input_required` responses back to whichever in-process awaiter is blocked on it) is
**in-memory only** — it's a plain event, not backed by external storage. That works fine when
dispatch and resolution happen to land on the same process, but this sample's whole point is that
they might not.

To close that gap, `AzureTableMcpTaskStore` durably persists resolved input responses in the same
Table Storage row (`ResolvedInputResponsesJson`), and exposes an additional
`TryGetResolvedInputResponseAsync` method that the executing worker polls after issuing an
`input_required` request — regardless of which instance originally issued the request or which
instance later received the `tasks/update` call that resolved it. This is documented here as a
deliberate, additive workaround for a real gap in the extension package's current (`2.1.0`)
in-memory design, not a criticism of the package's synchronous, single-process use case.

## Protocol features implemented

| Feature | Where |
|---|---|
| Capability negotiation (client opts into Tasks extension at `initialize` or per-call `_meta`) | [`DurableTaskCallToolFilter.HasTaskExtensionOptIn`](src/McpTasksApp.Server/Tasks/DurableTaskCallToolFilter.cs) |
| Protocol-version gate (`2026-07-28`+) | [`TaskProtocolGate`](src/McpTasksApp.Server/Tasks/TaskProtocolGate.cs) (reimplements the SDK's internal `IsJuly2026OrLaterProtocolVersion` check, since it isn't public) |
| Synchronous fallback (non-Tasks clients, or older protocol versions) | Same filter falls through to `next()`, running the tool inline |
| `tasks/get` | `WithTasks()`'s built-in handler, backed by `AzureTableMcpTaskStore` |
| `tasks/update` (`input_required` approval) | Built-in handler + `AzureTableMcpTaskStore` resolved-response persistence (see above) |
| `tasks/cancel` | Built-in handler sets a cancellation flag in the store; `ServiceBusTaskWorker` observes it cooperatively mid-execution via `DurableToolExecutionContext.IsCancelledAsync()` |
| Completion / failure / TTL | `AzureTableMcpTaskStore.SetCompletedAsync` / `SetFailedAsync`; TTL enforced both by the store (`TimeToLive`) and a Service Bus message TTL as a backstop |
| Idempotent duplicate delivery | Broker-level `requiresDuplicateDetection` (Service Bus, keyed on `MessageId = TaskId`) **and** store-level: `UpdateIfNotTerminalAsync` guards every mutation so a terminal task (`completed`/`failed`/`cancelled`) can never be overwritten by a redelivered message |
| Retries / dead-letter | `ServiceBusTaskWorker` abandons on transient failure (Service Bus redelivers per `maxDeliveryCount`); once exhausted the broker dead-letters and the store is marked `failed` |
| Cross-instance polling | Any instance can serve `tasks/get`/`tasks/update`/`tasks/cancel` for any task, because all state is in Table Storage, not process memory (`clientAffinityEnabled=false`) |
| Realistic long-running tool | [`generate_compliance_report`](src/McpTasksApp.Server/Tools/ComplianceReportTool.cs) — simulated ~45–60s cloud compliance scan with staged progress, a conditional `input_required` approval gate, and cooperative cancellation |

## Project layout

```
azure.yaml                          azd project file
infra/                              Bicep (subscription-scoped main.bicep + modules)
src/McpTasksApp.Server/             The MCP server (ASP.NET Core minimal hosting, .NET 9)
  Program.cs                        DI wiring, MCP builder chain, OpenTelemetry/App Insights
  Tasks/                            Durability plumbing (store, dispatcher, worker, filter, options)
  Tools/                            EchoTool (trivial) + ComplianceReportTool (the durable demo tool)
src/McpTasksApp.Client/             Companion harness: sync fallback, disconnect/reconnect +
                                     approval, and cancel scenarios against a running server
tests/McpTasksApp.Server.Tests/     xunit: store/protocol/serialization unit tests +
                                     WebApplicationFactory-based integration tests
```

## Local development

**Prerequisites**: .NET 9 SDK, [Azurite](https://github.com/Azure/Azurite) (`npm install -g
azurite` or the VS Code extension) for local Table Storage, and either a real Azure Service Bus
namespace (dev/test tier is fine) or your own emulator for full end-to-end worker testing. This
sample's own development/CI sandbox did not have a working Service Bus emulator available (no
Docker daemon), so the automated test suite covers everything **except** an actual message round
trip through a live broker — see [Testing](#testing) for exactly what that means and how the
client harness fills the gap.

1. Start Azurite: `azurite --silent --location <some-directory>`
2. Configure a Service Bus connection string for local dev (`dotnet user-secrets set
   "DurableTasks:ServiceBusConnectionString" "<your-dev-namespace-connection-string>" --project
   src/McpTasksApp.Server`), or point `DurableTasks:ServiceBusNamespace` at a namespace you can
   authenticate to locally via `az login` + `DefaultAzureCredential`.
3. Run the server: `dotnet run --project src/McpTasksApp.Server`
4. Run the client harness against it: `dotnet run --project src/McpTasksApp.Client -- http://localhost:<port>`
   — this exercises all three scenarios (synchronous fallback, durable dispatch with
   disconnect/reconnect/approval, and cancellation) end to end.

`appsettings.Development.json` already defaults `DurableTasks:StorageConnectionString` to
`UseDevelopmentStorage=true` (Azurite's well-known connection string), so no configuration is
needed for Table Storage locally.

## Testing

- **Unit tests** (`TaskProtocolGateTests`, `TaskWorkItemSerializationTests`): pure logic and the
  Service Bus message wire-format contract — no external dependencies.
- **Store tests** (`AzureTableMcpTaskStoreTests`): run against a real Azurite instance (skipped
  gracefully with a clear reason if Azurite isn't reachable). Covers create/get, cross-instance
  visibility, idempotent terminal-state protection (the core duplicate-delivery guarantee),
  cancel semantics, the full `input_required` set/resolve flow (including cross-instance
  resolution lookup), status-message updates, and TTL expiry.
- **Integration tests** (`McpServerIntegrationTests`): spin up the real ASP.NET Core + MCP pipeline
  in-process via `WebApplicationFactory<Program>`, driven by a real `McpClient` over the
  `TestServer`'s in-memory `HttpClient`. Covers capability negotiation, `tools/list`, a synchronous
  `EchoTool` call, and a `tasks/get`-on-unknown-id error path.
- **Deliberately out of automated-test scope**: an actual Service Bus message round trip (enqueue
  → worker receive → execute → complete) for the `generate_compliance_report` tool. This requires
  a live broker, which wasn't available in this sample's own CI/dev sandbox. The
  `McpTasksApp.Client` harness is the designated tool for that validation once a real/emulated
  Service Bus is available alongside Azurite — run it against a live server as described above.
  **This has been manually validated end-to-end**: after `azd provision`/`azd deploy` to a real
  Azure subscription, running the client harness against the deployed App Service endpoint
  exercised all three scenarios successfully — including the durable task surviving a full client
  disconnect/reconnect, cross-instance `tasks/get` polling, `input_required` approval resolved from
  a different connection than the one that created the task, and `tasks/cancel` observed and
  honored mid-execution by the Service Bus-backed worker. No output, logs, or resource identifiers
  from that run are included in this repository (see
  [Public content policy](#public-content-policy)).

Run all automated tests: `dotnet test tests/McpTasksApp.Server.Tests/McpTasksApp.Server.Tests.csproj`

## Deployment (azd)

This sample uses the [Azure Developer CLI](https://aka.ms/azd) with a subscription-scoped
`infra/main.bicep` that provisions:

- An App Service Plan (Linux, Basic B1 — a cost-conscious demo SKU) and App Service
  (`clientAffinityEnabled=false`, system-assigned managed identity, HTTPS-only, TLS 1.2 minimum).
- A Storage account (Standard_LRS) with a single Table and **shared-key access disabled**
  (`allowSharedKeyAccess: false`) — the App Service's managed identity is the only way in, granted
  the built-in **Storage Table Data Contributor** role.
- A Service Bus namespace (Standard tier — required for duplicate detection, which the Basic tier
  doesn't support) with **local auth disabled** (`disableLocalAuth: true`) and a queue configured
  with `requiresDuplicateDetection`, `maxDeliveryCount`, and dead-lettering on expiration. The App
  Service's managed identity is granted the built-in **Azure Service Bus Data Owner** role.
- A Log Analytics workspace + workspace-based Application Insights component.

```bash
azd auth login
azd env new <your-environment-name>
azd up
```

`azd up` will prompt for a target subscription and Azure region; **only deploy to a subscription
you are explicitly authorized to use for this sample.** `azd env`/`.azure/` local outputs
(including any real resource names, hostnames, and connection strings) are gitignored and must
never be committed — see [Public content policy](#public-content-policy).

To validate the Bicep without deploying: `az bicep build --file infra/main.bicep` or `azd provision
--preview`.

## Choice matrix: App Service vs. Durable Functions vs. Container Apps/Jobs

All three are legitimate, well-supported ways to run durable, long-running MCP tool execution on
Azure. Which one fits best depends on what's *already* true about your workload — this is not a
"best overall" ranking.

| | **App Service** (this sample) | **Durable Functions** | **Container Apps / Jobs** |
|---|---|---|---|
| **Best fit when...** | You're adding an MCP endpoint to an **existing always-on web app or API** and want it to share that app's deployment pipeline, scaling rules, networking, and lifecycle. | Your workload is naturally an **orchestration**: checkpointed multi-step workflows, timers/delays, fan-out/fan-in, or human-in-the-loop patterns that map cleanly onto the Durable Task Framework's orchestrator/activity model. | Your workload is **container-native**, needs **event-driven autoscaling** (including scale-to-zero) for isolated background workers, or you want independent scaling/versioning of the MCP endpoint vs. its task workers as separate containers/jobs. |
| **Durability model** | External stores you own and wire up explicitly (this sample: Table Storage + Service Bus) — full control, but you're responsible for the plumbing (as this sample demonstrates). | Built-in, automatic checkpointing of orchestrator state (event sourcing) — durability is a first-class framework feature, not something you build. | You bring your own durability (a queue/database), same as App Service — Container Apps Jobs adds first-class event-driven **scaling** of that work (e.g. KEDA scalers on a queue length) rather than durability itself. |
| **Execution model** | Always-on process(es); you manage concurrency and background work (this sample: `IHostedService` worker) yourself. | Serverless functions; the framework manages replay/scheduling of orchestrator code. | Containers, scaled independently per revision/job; can scale to zero when idle. |
| **Operational fit** | Fits naturally if you already operate App Service (deployment slots, VNet integration, existing App Service Plan) and want one more endpoint on it. | Fits naturally if you already think in Functions/bindings and want orchestration semantics (retries, sub-orchestrations, timers) without writing them yourself. | Fits naturally if you already operate on containers/Kubernetes-adjacent tooling and want isolated, independently-scaled workers or scheduled jobs. |
| **What you give up** | You own the durability wiring (as here) — more code, but full control over the storage/queue technology and its cost/latency tradeoffs. | Orchestrator code has replay constraints (must be deterministic) that take some getting used to; less natural fit if you want a simple always-on HTTP endpoint with no orchestration. | Not "always-on" by default in the same way as App Service; if your MCP endpoint itself needs to be always warm and tightly coupled to an existing web app's lifecycle, that's more App Service's niche than Container Apps'. |

**In short**: this sample's architecture (App Service + Table Storage + Service Bus) is a great fit
when MCP is one more capability bolted onto an app you already run on App Service. If you're
building new, orchestration-heavy workflows from scratch, Durable Functions likely gets you there
with less custom plumbing. If your task execution is naturally container-shaped and
independently scaled from the MCP endpoint itself, Container Apps/Jobs is worth a close look.

## Public content policy

This repository must never contain, in any tracked file: subscription names/IDs, tenant/account
identity, real resource names, resource IDs, endpoints/hostnames, app IDs, logs, or deployment
output values. All examples in this README and elsewhere use explicit placeholders
(`<your-environment-name>`, `<your-dev-namespace-connection-string>`, etc.). `azd`'s own local
state (`.azure/`) and build output are excluded via `.gitignore`.
