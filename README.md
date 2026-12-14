# AI Studio

AI Studio is a C# application with a built-in agent runner, a desktop window, a headless server, and an optional cloud gateway. Git stores company configuration, context, prompts, and skills. PostgreSQL tracks work, conversations, execution, approvals, and sync. Codex, Claude Code, and GitHub Copilot run through their existing CLI profiles on each worker machine.

## Start locally

Install the .NET 10 SDK for source builds and Docker with Compose for the bundled PostgreSQL setup. The published executable can also run against an existing PostgreSQL instance using `DATABASE_URL`.

```sh
./scripts/start-local.sh
./scripts/start-local.sh --headless
```

On Windows use PowerShell 7 and `./scripts/start-local.ps1` (add `-Headless` to run without a desktop window). The app opens its own desktop window by default. Open [the local dashboard](http://127.0.0.1:4317) from a browser if the service is already running headless. Closing the window leaves work running. The start script sets up a private local `.env` and starts PostgreSQL on loopback port 55432. The database volume persists after a stop. If the service was started in a foreground terminal, stop it with Ctrl-C before stopping PostgreSQL.

For a self-contained release, use `dotnet publish Studio/Studio.csproj -c Release -r osx-arm64 --self-contained` (use `win-x64` for PCVR and `linux-x64` for Linux). Headless mode is suitable for service managers. Desktop packaging uses Photino and the OS webview. Linux windowed use requires the supported system WebKit libraries.

## Work, conversations, and context

Create a company and an agent. The built-in runner appears in **Runners** automatically. AI Studio detects the GitHub remote of each linked checkout. If a work checkout has no GitHub remote when it is linked, AI Studio checks again when it needs the issue source and saves the detected repository in the company configuration. **Work** shows a paginated list of open issues by default. Filter by repository, status, and labels from GitHub. Choose **Prepare run** on an issue to create its execution record, and **View execution** to see its existing runs and reviews. Use **Refresh issues** to reload the list and **Refresh issue** to update a prepared execution from GitHub.

Pick a runner profile when queuing a run. Profiles are configured separately on each runner and use that machine’s credentials. Choose execution permissions when editing a profile under **Runners → your machine**. **Workspace sandbox** is the default. **Full access** uses the runner’s filesystem and network permissions. On a remote runner, set the Codex profile’s `sandboxMode` to `workspace-write` or `danger-full-access` in its relay configuration. Work assigned to a parent agent receives a tracked execution subagent and uses that child identity for the run and tools. The same execution identity resumes on a retry. For local testing, the sample relay configuration opts into a **Local demo** profile with `enableDemoProfile`. Approval records an operator decision. The repository's existing PR and CI process handles landing.

Open an agent under **Agents** to see its conversational thread, choose a conversation-capable runner profile, and send a message. Parent replies use a separate queue and an isolated conversational invocation. They have no execution workspace or MCP task tools. Messages and jobs are saved in Postgres. The app pushes wake notifications over a direct runner stream, and a reconnect or fallback check catches up from durable state. Long-running one-shot CLI sessions retrieve new messages with their inbox tool or on a later turn.

Use **Chats** to start a discussion with people and agents. Company operators can issue a personal token under **Add person**. Participants sign in at `/#chat` and see the threads they belong to. Chats keep a paginated history in PostgreSQL. Agents always read messages in one-to-one chats. In group chats, **@mentions** and **Ask agents to reply** target specific agents. An unaddressed group post wakes the other agents to read it. Each agent decides whether to post a reply. Agents with a Codex, Claude Code, or Local demo conversation profile can participate. Execution agents can use `company_directory`, `chat_start`, `chat_list`, `chat_read`, and `chat_send` to start or continue chats.

Codex and Claude Code can look up connected GitHub issues from chat. When an agent's work scope is undefined, it uses the open issues across all connected repositories as the available work queue. A lookup, issue creation, issue update, or subagent launch returns a job ID immediately. AI Studio resumes the originating chat with the result after the operation finishes. The runner handles chat and execution independently. An operator can ask an agent to create, edit, close, or reopen an issue. When the issue has a tracked run, AI Studio requires approval before closing it. A parent can consult standing agents through the chat tools and discover available worker roles with `worker_roles`. It can pass a role, team, focused brief, and optional linked issue to `start_subagent`. The worker gets the selected role prompt and applicable policies, and the selection persists on retries.

The **Organization** tree shows departments, teams, roles, agents, repositories, context, and prompts at their assigned scope. Use the **⋯** menu on a row to add items valid for that scope. Link the company repository to enable configuration edits. A team can use company-wide roles and roles from its own department or an ancestor.

### Activities, approvals, and watchers

Use **Activities → Workflows** to define ordered checks and role approvals for a company or team. Use a type such as `purchase`, `release`, or `experiment` to track any business request. Workers can submit a request against a configured workflow with the `request_approval` MCP tool. Configure `run-review` to gate work acceptance and `policy-change` to gate application of an agent's policy proposal. A workflow version is fixed when its activity is created. Revising the evidence records the prior revision and requires new decisions.

In **Activities → Approvers**, issue a named personal token tied to an organizational role and optional team. The approver enters that token in **My approvals** at `/#approvals`, including on mobile through a configured gateway. The system records who decided, which evidence revision they reviewed, and their note. Workflow decisions and configuration require a reachable leader.

In **Activities → Watchers**, match a lifecycle event or a running-time limit. For example, watch `run` activities that exceed 600 seconds and notify the efficiency agent. A watcher can also create a tracked follow-up task. Alerts, inbox delivery, and follow-up creation are durable and deduplicated. A configured conversation route wakes the recipient when possible. Follow-up tasks enter **Work** ready to schedule. Generic activities record checks, decisions, and outcomes. Integrated actions such as applying a policy or accepting work enforce their gate at the action itself.

### Git-backed company configuration and context

In **Organization**, select **Link company repository**, then use **Choose folder…** or paste an absolute path. Select an existing local checkout or an empty folder. AI Studio initializes new company repositories and creates the first commit. It assigns the repository alias and adds the checkout to this machine’s runner configuration. After setup, choose **Repository** from the company row’s **⋯** menu to register a work repository. Other full peers can select their local checkout from the corresponding repository entry. The picker needs a desktop session on the machine hosting the checkout. On Linux it uses Zenity or KDialog.

Linking writes `.ai-studio/companies/<company-id>/definition.json`, which records the organization, agent definitions and assignments, work repository registry, approval role assignments, workflow definitions, and watchers. AI Studio commits configuration changes and updates the PostgreSQL projection used by routing and approval checks. Edit the managed definition through AI Studio. Git excludes credentials, local checkout paths, and execution records.

Company knowledge is stored as Markdown. The first link copies existing database context into the checkout. Context entries can be policies, wiki pages, memories, or references. An agent can have any combination of team and role assignments, including none. A worker inherits company scope, its assigned teams and their department chains, and its assigned roles. Team-specific agent tools take a team ID when the agent has multiple teams. Automatic run workflows use the first assigned team.

The repository starts with an editable **Using AI Studio** company prompt. Use **⋯ → Prompt** under a company, department, team, role, or agent to add optional instructions. Use **⋯ → Policy** for rules agents must follow. The Markdown editor is shared by prompts, policies, and other context. Applicable policy text loads automatically with the session instructions, and `context_index` lists its references separately from search results. Ordinary context remains available on demand. Work runs use their recorded Git revision. Claude receives system instructions, Codex receives developer instructions, and Copilot receives its supported custom instructions.

Worker instructions start with `context_index`, which gives the worker its team, role, department chain, visible document paths, and repository aliases from the run's company revision. Workers use `context_search` and `context_get` for reading, `record_memory` to record evidence-backed team lessons, and `propose_policy_change` to request a policy edit. Operators review and apply proposals under **Organization → Policy proposals**.

When adding a prompt, policy, or context entry, choose a template and select **Use template** to copy its title and Markdown into the draft. Saving writes the edited copy to the selected scope in the company repository. The AI Studio source holds the built-in Markdown templates under `templates/`, including **GitHub Work Delivery**.

```text
company-repo/
  context/
    company/                    # Shared Markdown
    departments/<department-id>/
    teams/<team-id>/products/<product>/overview.md
    roles/<role-id>/
  .agents/skills/<skill-name>/SKILL.md
  departments/<department-id>/.agents/skills/<skill-name>/SKILL.md
  teams/<team-id>/.agents/skills/<skill-name>/SKILL.md
  roles/<role-id>/.agents/skills/<skill-name>/SKILL.md
```

Git scope folders use stable organization IDs so changing a display name does not move content. App edits create commits and advance the recorded revision on `ai-studio-context/<company-id>`. Publish the branch through your Git workflow before expecting other machines to have the new commit. The company’s repository settings show the recorded revision and let you link this machine’s checkout. Runs preserve the commit they started with for resumption.

### Skills in both repositories

The work checkout remains the run’s working directory. Both repos can hold standard `.agents/skills` packs. AI Studio reads the pinned company commit and materializes the worker’s approved skills for the current harness. Codex and Copilot discover them inside the detached checkout, and Claude receives a temporary skills-only plugin. Temporary files stay out of the delivered patch. The work repo wins same-name collisions and the run log shows which company skill was skipped. Department, team, and role packs are resolved from the worker’s assignment. Hand-offs record the company and work commits.

Select a work repository under **Organization → Edit checkout scope** to set its sparse checkout directories. Enter repository-relative directories one per line, or leave the list blank for a full checkout. Runners include the repository’s skill directories. An agent with shell access can expand its worktree with `git sparse-checkout add -- <directory>`, and retries reuse the checkpoint’s expanded scope.

### Microsoft IQ boundary

The C# `ICompanyContextReader` contract exposes scoped search and lookup. Local editing is part of `ICompanyContextProvider`. AI Studio keeps its team/role model independent of both contracts. [Foundry IQ](https://learn.microsoft.com/en-us/microsoft-iq/) is a candidate for curated knowledge retrieval. [Fabric IQ ontology](https://learn.microsoft.com/en-us/fabric/iq/ontology/overview) can represent the organizational entities and their relationships. [Work IQ](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/work-iq) provides permission-aware Microsoft 365 context. A live Microsoft IQ adapter and tenant authentication are outside this local Git provider.

## Account profiles and checkouts

Open **Runners**, choose the machine, and choose **Add account** to sign in to Codex, Claude Code, or GitHub Copilot. Each account uses its own local configuration directory. On the same runner, choose **New profile** to order the allowed account and model combinations, set the capacity to reserve on each account, and choose a default reasoning effort and execution permissions. Select the profile when configuring an agent's chat route or starting work. Existing direct-account assignments need a runner profile before they can run. Standalone relays can define the same settings in their local JSON configuration under `routingProfiles`.

The runner chooses an eligible model on each chat wake and work invocation. A positive reserve requires a usable quota reading. A clear provider rejection before any work began lets the runner try the next account. The `model_options` and `model_select` tools let an agent discover the allowed choices and set a preference for its next invocation on that runner profile.

Open **Usage** from the left sidebar to see account usage. Codex and Claude Code can report live subscription limits. Claude Code also provides a fallback reading during sessions. Usage without a provider reading is shown as unavailable.

For a terminal setup, use `codex login`, `copilot login`, or `./scripts/add-claude-account.sh <account-id> "<display name>"`. The sample `relay/config.example.json` also shows how to configure separate profile paths. Profiles managed through locally supplied credentials can use `envFrom`. A working CLI sign-in can still require a valid subscription before the first model run.

Map repository aliases to local Git checkouts. Portable checkpoints carry the agent's handoff and a Git patch up to 1 MiB. A destination checkout needs the checkpoint's base commit. The initial worktree is kept for manual recovery when a patch is unavailable or its lease expires.

Set `STUDIO_RELAY_WORK_SLOTS` when starting a runner to allow one to four simultaneous work runs. The default is one. Chat turns have a separate slot.

## Peer sync and cloud access

Give each full install its own PostgreSQL instance. Configure `STUDIO_PEER_ORIGIN` with the node's reachable HTTPS address and a private `STUDIO_ADMIN_TOKEN` of at least 24 characters. Set `STUDIO_PUBLIC_ORIGIN` when serving the browser from that address. Give all members the same separate `STUDIO_CLUSTER_TOKEN` of at least 32 characters. On a joining node with a fresh database, set `STUDIO_SYNC_UPSTREAM` to the existing leader. The resulting node and cluster identity survives restarts.

Every peer runs the same app. Local work and message creation can be queued while the leader is offline. When it returns, peers replay queued requests using stable IDs and persist the results. Followers use snapshots for accepted shared state in this version. In **Runners → Peer sync**, pause or finish active runs, then choose **Move master here** on the destination while the current leader is reachable. Independent cluster histories stay separate.

For phone access without direct LAN reachability, deploy the database-free **gateway** to Azure Container Apps. The leader connects outward and forwards phone requests over that connection. See [gateway deployment](deploy/README.md). Peers can sync over direct HTTPS or use the same gateway for outbound-only connectivity. Enable gateway transport on each peer and use a shared cluster token. The phone uses a single dashboard URL, and the gateway follows the current leader.

## Verify

```sh
dotnet build Studio/Studio.csproj
dotnet run --project tests/AiStudio.Integration
dotnet run --project deploy/GatewaySmoke/GatewaySmoke.csproj
```

The integration tests use isolated PostgreSQL schemas and demo accounts. Follow the C# test runner startup output for database settings. The gateway smoke runs entirely locally without Azure resources.

### Chat reply transport

Normal Chat routes use restricted Codex app-server or Claude Code with public reply streaming. Codex app-server needs an absolute file-backed login (the runner must be able to link the credential file), an explicitly configured `CODEX_API_KEY` or a managed `CODEX_ACCESS_TOKEN`. Keyring-only and wrapper-only logins without one of those credentials, and file-backed Windows logins without symlink permission, are unavailable on normal Codex Chat routes. Execution routes keep their configured account settings.

For a deliberately completion-only Codex Chat route, set `"chatCompletionOnly": true` on the Codex account in the runner’s local profile JSON and select a route without incremental Chat accounts. Both Chat composers identify that agent’s completion-only replies before Send. A route with an incremental account uses only incremental accounts for Chat, including when applying capacity reserves or image requirements.

### Chat images

A Codex relay profile can receive up to four PNG, JPEG, or WebP images of 10 MB each when its local configuration opts in with `"nativeChatImages": true` and the installed Codex CLI supports native image input. Set this on the existing profile entry in the relay's local JSON configuration. The relay advertises the capability on its next heartbeat. Only agents requested to reply receive image input. Claude Code and Local demo profiles can receive text requests.

To exercise attachment delivery against a local PostgreSQL database, build `Studio/Studio.csproj` and run `dotnet run --project tests/AiStudio.Integration -- --chats-only`. With Playwright and Chromium installed, set `STUDIO_TEST_IMAGE_BROWSER=1` to cover both composer entry points. Set `STUDIO_TEST_LIVE_CODEX=1` as well to run the synthetic image batch through an authenticated local Codex CLI. The live scenario submits generated color swatches. Run the integration suite without `--chats-only` for gateway handoff coverage.
