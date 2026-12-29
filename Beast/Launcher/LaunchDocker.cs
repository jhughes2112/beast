using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Launches and manages an Agent container through the docker or podman CLI (ContainerCli).
// Implements IAgentContext so BeastApp can swap it for NativeContext.
public class LaunchDocker : ILauncher
{
	private readonly string          _image;
	private readonly ClientLog       _log;
	private readonly SessionRecord   _session;
	private readonly AgentContainer? _existing;
	private readonly bool            _throwaway;
	private          string?         _containerId;
	private          string          _name = string.Empty;
	private          int             _hostPort;

	// Every agent container carries the id of the session it serves, read back to pair sessions with
	// their containers. Containers from earlier Beasts carry the old folder label, or none.
	public const  string SessionLabel   = "beast.session";
	private const string OldFolderLabel = "beast.folder";

	// One agent container on this machine. SessionId is empty for a container from an earlier Beast; such a
	// container serves no session and is only listed so it can be deleted.
	public sealed class AgentContainer
	{
		public readonly string Id;
		public readonly string Name;
		public readonly string SessionId;
		public readonly bool   Running;
		public readonly bool   CurrentImage;

		public AgentContainer(string id, string name, string sessionId, bool running, bool currentImage)
		{
			Id           = id;
			Name         = name;
			SessionId    = sessionId;
			Running      = running;
			CurrentImage = currentImage;
		}
	}

	// One container as `container inspect` prints it, in the fields beast reads. Docker and Podman print the
	// same names for these.
	internal sealed class ContainerState
	{
		public readonly string                     Id;
		public readonly string                     Name;
		public readonly Dictionary<string, string> Labels;
		public readonly bool                       Running;
		public readonly string                     Image;
		public readonly int                        AgentPort;

		private ContainerState(string id, string name, Dictionary<string, string> labels, bool running, string image, int agentPort)
		{
			Id        = id;
			Name      = name;
			Labels    = labels;
			Running   = running;
			Image     = image;
			AgentPort = agentPort;
		}

		public static ContainerState From(JsonElement item)
		{
			Dictionary<string, string> labels = new Dictionary<string, string>(StringComparer.Ordinal);
			if (item.TryGetProperty("Config", out JsonElement config) && config.ValueKind == JsonValueKind.Object
				&& config.TryGetProperty("Labels", out JsonElement found) && found.ValueKind == JsonValueKind.Object)
			{
				foreach (JsonProperty label in found.EnumerateObject())
				{
					labels[label.Name] = label.Value.ValueKind == JsonValueKind.String ? label.Value.GetString() ?? string.Empty : string.Empty;
				}
			}

			bool running = item.TryGetProperty("State", out JsonElement state) && state.ValueKind == JsonValueKind.Object
				&& state.TryGetProperty("Running", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;

			return new ContainerState(Text(item, "Id"), Text(item, "Name").TrimStart('/'), labels, running, Text(item, "Image"), PublishedAgentPort(item));
		}

		// The host port the agent's 13131 is published on; 0 when it has none (a stopped container has none).
		private static int PublishedAgentPort(JsonElement item)
		{
			int port = 0;
			if (item.TryGetProperty("NetworkSettings", out JsonElement network) && network.ValueKind == JsonValueKind.Object
				&& network.TryGetProperty("Ports", out JsonElement ports) && ports.ValueKind == JsonValueKind.Object
				&& ports.TryGetProperty("13131/tcp", out JsonElement bindings) && bindings.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement binding in bindings.EnumerateArray())
				{
					if (port == 0)
					{
						int.TryParse(Text(binding, "HostPort"), out port);
					}
				}
			}
			return port;
		}
	}

	// A string property, or empty when it is missing or not a string.
	private static string Text(JsonElement item, string name)
	{
		string text = string.Empty;
		if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
		{
			text = value.GetString() ?? string.Empty;
		}
		return text;
	}

	// The containers `container inspect` printed. It exits non-zero when one id is gone but still prints the
	// others, so its exit code is not read.
	internal static List<ContainerState> ParseInspect(string stdout)
	{
		List<ContainerState> states = new List<ContainerState>();
		string               json   = stdout.Trim();
		if (json.StartsWith('['))
		{
			using JsonDocument doc = JsonDocument.Parse(json);
			foreach (JsonElement item in doc.RootElement.EnumerateArray())
			{
				states.Add(ContainerState.From(item));
			}
		}
		return states;
	}

	// Every container among ids that still exists.
	private static List<ContainerState> Inspect(List<string> ids)
	{
		List<ContainerState> states = new List<ContainerState>();
		if (ids.Count > 0)
		{
			List<string> args = new List<string> { "container", "inspect" };
			args.AddRange(ids);
			states = ParseInspect(ContainerCli.Run(args).StdOut);
		}
		return states;
	}

	private static async Task<ContainerState?> InspectAsync(string id, CancellationToken cancellationToken)
	{
		(_, string stdout, _)       = await ContainerCli.RunAsync(new List<string> { "container", "inspect", id }, cancellationToken);
		List<ContainerState> states = ParseInspect(stdout);
		return states.Count > 0 ? states[0] : null;
	}

	// existing: the session's container, to start again; null to create one. throwaway (beast -p): the container
	// removes itself when its agent exits, so it goes even when Beast is killed, and StopAsync removes it at once.
	public LaunchDocker(string image, ClientLog log, SessionRecord session, AgentContainer? existing, bool throwaway)
	{
		_image     = image;
		_log       = log;
		_session   = session;
		_existing  = existing;
		_throwaway = throwaway;
	}

	public int HostPort
	{
		get
		{
			return _hostPort;
		}
	}

	// Every Beast agent container on this machine: those labelled with a session, and older ones (the
	// previous folder label, or an unlabelled beast_* name). Best effort: the runtime unreachable reads as none.
	public static List<AgentContainer> ListAgents(string image)
	{
		List<AgentContainer> agents        = new List<AgentContainer>();
		(int imageExit, string imageId, _) = ContainerCli.Run(new List<string> { "image", "inspect", "--format", "{{.Id}}", image });
		string current                     = imageExit == 0 ? imageId.Trim() : string.Empty;

		(int listExit, string listed, _) = ContainerCli.Run(new List<string> { "ps", "--all", "--quiet", "--no-trunc" });
		List<string> ids                 = new List<string>();
		if (listExit == 0)
		{
			foreach (string line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				ids.Add(line);
			}
		}

		foreach (ContainerState container in Inspect(ids))
		{
			bool labelled = container.Labels.TryGetValue(SessionLabel, out string? sessionId);
			bool older    = container.Labels.ContainsKey(OldFolderLabel);
			if (labelled || older || container.Name.StartsWith("beast_", StringComparison.Ordinal))
			{
				agents.Add(new AgentContainer(container.Id, container.Name, labelled ? sessionId ?? string.Empty : string.Empty,
					container.Running, current.Length > 0 && container.Image == current));
			}
		}
		return agents;
	}

	// The name of every container on this machine, for a new session's container name to avoid. One CLI call, where
	// ListAgents makes three; best effort, as ListAgents is.
	public static HashSet<string> ContainerNames()
	{
		HashSet<string> names            = new HashSet<string>(StringComparer.Ordinal);
		(int exitCode, string listed, _) = ContainerCli.Run(new List<string> { "ps", "--all", "--format", "{{.Names}}" });
		if (exitCode == 0)
		{
			foreach (string line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				names.Add(line);
			}
		}
		return names;
	}

	// Deletes a stopped agent container. Nothing of the user's is in it (the workspace, the worktree and the
	// session's conversations are host folders); only what was installed inside goes. Returns why not, or empty.
	public static string RemoveStopped(AgentContainer agent)
	{
		string error = string.Empty;
		if (agent.Running)
		{
			error = "it is running; stop it first";
		}
		else
		{
			(int exitCode, _, string stderr) = ContainerCli.Run(new List<string> { "rm", agent.Id });
			if (exitCode != 0)
			{
				error = stderr.Trim();
			}
		}
		return error;
	}

	// Stops a running agent container. The Beast window connected to it loses its connection. Returns why
	// it could not, or empty.
	public static string StopAgent(AgentContainer agent)
	{
		string error                     = string.Empty;
		(int exitCode, _, string stderr) = ContainerCli.Run(new List<string> { "stop", "-t", "10", agent.Id });
		if (exitCode != 0)
		{
			error = stderr.Trim();
		}
		return error;
	}

	// Starts the session's container again when it has one made from the current agent image, keeping
	// everything inside it. A container from an older image is replaced, as is having none: the new one is
	// created under name. The caller never hands over a running container: that session is busy elsewhere.
	public async Task<int> StartAsync(string name, CancellationToken cancellationToken)
	{
		_name = name;
		int port;
		if (_existing != null && _existing.CurrentImage)
		{
			port = await ResumeAsync(_existing, cancellationToken);
		}
		else
		{
			if (_existing != null)
			{
				await ContainerCli.RunCheckedAsync(new List<string> { "rm", "--force", _existing.Id }, cancellationToken);
			}

			port = await CreateAsync(name, cancellationToken);
		}
		return port;
	}

	// /etc/hosts entries for the container: host.docker.internal, plus every name this machine's own DNS gives
	// it, all pointing at Docker's host gateway (which reaches the host's own ports under Docker Desktop). The
	// names are the hostname, the canonical name and aliases the resolver returns for it, and, for an
	// unqualified hostname, the hostname with each DNS suffix the network configured, as a resolver's search
	// list would. A container can't use the host's resolver, so without these the machine's name is unknown inside.
	private static async Task<List<string>> HostAliasesAsync(CancellationToken cancellationToken)
	{
		List<string> names    = new List<string>();
		string       hostname = Dns.GetHostName();
		AddName(names, hostname);
		try
		{
			IPHostEntry entry = await Dns.GetHostEntryAsync(hostname, cancellationToken);
			AddName(names, entry.HostName);
			foreach (string alias in entry.Aliases)
			{
				AddName(names, alias);
			}
		}
		catch (SocketException)
		{
		}

		if (!hostname.Contains('.'))
		{
			AddName(names, $"{hostname}.{IPGlobalProperties.GetIPGlobalProperties().DomainName}");
			foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
			{
				try
				{
					if (nic.OperationalStatus == OperationalStatus.Up)
					{
						AddName(names, $"{hostname}.{nic.GetIPProperties().DnsSuffix}");
					}
				}
				catch (PlatformNotSupportedException)
				{
				}
			}
		}

		List<string> hosts = new List<string> { "host.docker.internal:host-gateway" };
		foreach (string name in names)
		{
			hosts.Add($"{name}:host-gateway");
		}

		return hosts;
	}

	// Adds a host name once (names are case-insensitive), without a trailing dot. Blank names, a hostname
	// with an empty suffix ("omegasaur."), and localhost are skipped.
	private static void AddName(List<string> names, string name)
	{
		string clean = name.Trim().TrimEnd('.').ToLowerInvariant();
		if (clean.Length > 0 && clean != "localhost" && !names.Contains(clean))
		{
			names.Add(clean);
		}
	}

	private async Task<int> ResumeAsync(AgentContainer existing, CancellationToken cancellationToken)
	{
		_containerId = existing.Id;
		await ContainerCli.RunCheckedAsync(new List<string> { "start", existing.Id }, cancellationToken);

		_hostPort = await PublishedPortAsync(existing.Id, cancellationToken);
		_log.Verbose($"[docker] Started container {existing.Id} again on host port {_hostPort}");
		return _hostPort;
	}

	// The host port Docker published the agent's 13131 on, read from the running container. Docker picks it
	// (and picks again on every start), so two sessions launched together can never claim the same port.
	private async Task<int> PublishedPortAsync(string containerId, CancellationToken cancellationToken)
	{
		ContainerState? info = await InspectAsync(containerId, cancellationToken);
		int             port = info != null ? info.AgentPort : 0;
		if (port == 0)
		{
			throw new InvalidOperationException("The session's agent container has no published port; delete its agent from the session menu and start again.");
		}

		return port;
	}

	private async Task<int> CreateAsync(string name, CancellationToken cancellationToken)
	{
		// The host queries are independent, so they run together; each is awaited where its answer is used.
		Task<string>                       gitNameTask  = HostGitConfigAsync(_session.Folder, "user.name",  cancellationToken);
		Task<string>                       gitEmailTask = HostGitConfigAsync(_session.Folder, "user.email", cancellationToken);
		Task<(string Kernel, bool Nvidia)> runtimeTask  = RuntimeInfoAsync(cancellationToken);
		Task<List<string>>                 hostsTask    = HostAliasesAsync(cancellationToken);

		// Worktree session: the repository is bound to /git as the reference checkout and the session's
		// worktree folder to /workspace, where all tools operate. The agent runs `git worktree add /workspace`
		// against /git once it is up, using the branch passed as the --worktree-branch startup argument.
		// Bare session: the folder is bound straight to /workspace with no /git and no branch, so the agent
		// operates in place and skips all git worktree setup.
		// Either way ~/.beast is bound to /root/.beast, and the agent keeps its conversations, logs and the
		// attachments the client stages in the
		// session's own state folder (--state-dir), out of the user's project. That folder is bound on its own
		// at /root/.beast-state, since the sessions folder may live outside ~/.beast (sessionsDir); /root is
		// root's alone, so the sandboxed shell cannot reach it any more than /root/.beast.
		string beastConfigDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beast");
		Directory.CreateDirectory(beastConfigDir);
		Directory.CreateDirectory(_session.StateDir);

		List<string> cmd   = new List<string> { "--state-dir", "/root/.beast-state", "--host-machine", HostMachine() };
		List<string> binds = new List<string>();
		if (_session.IsBare)
		{
			binds.Add($"{_session.Folder}:/workspace");
		}
		else
		{
			Directory.CreateDirectory(_session.WorktreePath);
			cmd.Add("--worktree-branch");
			cmd.Add(_session.Worktree);
			binds.Add($"{_session.Folder}:/git");
			binds.Add($"{_session.WorktreePath}:/workspace");
		}
		binds.Add($"{beastConfigDir}:/root/.beast");
		binds.Add($"{_session.StateDir}:/root/.beast-state");

		// Git identity: the host's name/email live in the user's global gitconfig, which is never bound into
		// the container, so git in there has no author and refuses to commit. These are the variables git
		// itself reads (they override every config file), and setpriv keeps the container environment, so
		// the agent's commit_and_rebase and the model's own shell both see them. Resolved from the launch
		// folder so a repo-local identity wins over the global one, exactly as the host's git would do.
		List<string> env      = new List<string>();
		string       gitName  = await gitNameTask;
		string       gitEmail = await gitEmailTask;
		if (gitName.Length > 0 && gitEmail.Length > 0)
		{
			env.Add($"GIT_AUTHOR_NAME={gitName}");
			env.Add($"GIT_AUTHOR_EMAIL={gitEmail}");
			env.Add($"GIT_COMMITTER_NAME={gitName}");
			env.Add($"GIT_COMMITTER_EMAIL={gitEmail}");
		}
		else if (!_session.IsBare)
		{
			// Only a worktree session commits (commit_and_rebase integrates its branch), so only it needs warning.
			_log.Error("No git user.name/user.email found on the host; commits inside the container will fail until `git config --global user.name` and `user.email` are set.");
		}

		// Docker's WSL2 backend can hand the container the host GPU: /dev/dxg plus the WSL driver libraries
		// let the browser's WebGL run on the real GPU instead of software rendering.
		(string kernel, bool nvidia) = await runtimeTask;
		List<string> devices         = new List<string>();

		// clockfs, which makes file times repeatable for a seeded model. Whether one is seeded is only known
		// at its first request, so every container has to be able to mount it. Only the root agent keeps
		// the capability: the model's shell drops it, and the agent takes the device away from it (Sandbox).
		devices.Add("/dev/fuse:/dev/fuse:rwm");
		if (kernel.Contains("WSL2", StringComparison.OrdinalIgnoreCase))
		{
			devices.Add("/dev/dxg:/dev/dxg:rwm");
			binds.Add("/usr/lib/wsl:/usr/lib/wsl:ro");
		}

		// `--gpus all`: when the host has the NVIDIA container runtime, ask it to mount the driver libraries
		// (CUDA, nvidia-smi, and with the image's NVIDIA_DRIVER_CAPABILITIES=all the video and graphics
		// families too). Requesting the "nvidia" driver on a host without that runtime fails container
		// creation outright, hence the gate. /dev/dri is not mapped: Beast's hosts are Windows, and neither
		// Docker Desktop VM (WSL2 or Hyper-V) exposes it, and a missing host device also fails creation.
		List<string> extraHosts = await hostsTask;

		// The runtime's default hostname is the container's random ID, which anything printing the hostname
		// would show. The label says which session this is, read back by every launch (ListAgents) to pair it
		// with its record. Port 13131 is published on 127.0.0.1 with no host port, so the runtime assigns a
		// free one when the container starts. One run call creates and starts it, which saves a CLI call (about 150 ms).
		List<string> args = new List<string>
		{
			"run",
			"--detach",
			"--name", name,
			"--hostname", "beast",
			"--workdir", "/workspace",
			"--label", $"{SessionLabel}={_session.Id}",
			"--publish", "127.0.0.1::13131/tcp",
			"--cap-add", "SYS_ADMIN",
			// A small init as the first process: it passes docker stop's SIGTERM to the agent and reaps the orphans of model
			// commands, which the agent as the first process would leave as zombies.
			"--init"
		};
		if (_throwaway)
		{
			args.Add("--rm");
		}

		foreach (string variable in env)
		{
			args.Add("--env");
			args.Add(variable);
		}
		foreach (string host in extraHosts)
		{
			args.Add("--add-host");
			args.Add(host);
		}
		foreach (string bind in binds)
		{
			args.Add("--volume");
			args.Add(bind);
		}
		foreach (string device in devices)
		{
			args.Add("--device");
			args.Add(device);
		}
		if (nvidia)
		{
			args.Add("--gpus");
			args.Add("all");
		}

		// Startup arguments to the agent entrypoint follow the image (config never travels as env vars; the git
		// identity above is the one exception because git reads it natively).
		args.Add(_image);
		args.AddRange(cmd);

		string created = await ContainerCli.RunCheckedAsync(args, cancellationToken);
		_containerId   = LastLine(created);
		_hostPort      = await PublishedPortAsync(_containerId, cancellationToken);
		_log.Verbose($"[docker] Container created and started: {name} ({_containerId}) on host port {_hostPort}");
		return _hostPort;
	}

	// What the agent is told about this computer. OSDescription on macOS names only the Darwin kernel.
	private static string HostMachine()
	{
		string os = OperatingSystem.IsMacOS() ? $"macOS {Environment.OSVersion.Version}" : RuntimeInformation.OSDescription;
		return $"{os}, {RuntimeInformation.OSArchitecture}";
	}

	// The runtime VM's kernel version and whether the NVIDIA container runtime is registered. A WSL2 kernel is
	// the only backend that exposes /dev/dxg. Docker Desktop lists the nvidia runtime once GPU support is
	// enabled; a native Linux host lists it after installing nvidia-container-toolkit. Docker prints
	// KernelVersion and Runtimes at the top level; Podman prints host.kernel and has no such runtime list.
	private static async Task<(string Kernel, bool Nvidia)> RuntimeInfoAsync(CancellationToken cancellationToken)
	{
		string kernel          = string.Empty;
		bool   nvidia          = false;
		string json            = await ContainerCli.RunCheckedAsync(new List<string> { "info", "--format", "{{json .}}" }, cancellationToken);
		using JsonDocument doc = JsonDocument.Parse(json);
		JsonElement root       = doc.RootElement;

		kernel = Text(root, "KernelVersion");
		if (kernel.Length == 0 && root.TryGetProperty("host", out JsonElement host))
		{
			kernel = Text(host, "kernel");
		}
		if (root.TryGetProperty("Runtimes", out JsonElement runtimes) && runtimes.ValueKind == JsonValueKind.Object)
		{
			nvidia = runtimes.TryGetProperty("nvidia", out _);
		}

		return (kernel, nvidia);
	}

	// The last non-empty line: create prints the new container's id last, after any pull progress.
	private static string LastLine(string text)
	{
		string last = string.Empty;
		foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			last = line;
		}
		return last;
	}

	// One value from the host's effective git config as seen from cwd (repo-local, then global, then
	// system). Empty when unset or when git is not on the host PATH.
	private static async Task<string> HostGitConfigAsync(string cwd, string key, CancellationToken ct)
	{
		string value = string.Empty;
		try
		{
			ProcessStartInfo psi = new ProcessStartInfo
			{
				FileName               = "git",
				WorkingDirectory       = cwd,
				RedirectStandardOutput = true,
				RedirectStandardError  = true,
				UseShellExecute        = false,
				CreateNoWindow         = true
			};
			psi.ArgumentList.Add("config");
			psi.ArgumentList.Add("--get");
			psi.ArgumentList.Add(key);
			using Process? proc = Process.Start(psi);
			if (proc != null)
			{
				string output = await proc.StandardOutput.ReadToEndAsync(ct);
				await proc.WaitForExitAsync(ct);
				if (proc.ExitCode == 0)
				{
					value = output.Trim();
				}
			}
		}
		catch (Win32Exception)
		{
			// git is not on the host PATH: leave the identity empty and let the launch log say so.
		}
		return value;
	}

	// True while the container is still running. False once it has exited (e.g. the agent crashed on
	// bad config), or if it cannot be inspected.
	public Task<bool> IsAliveAsync()
	{
		bool alive = false;
		if (_containerId != null)
		{
			List<ContainerState> states = Inspect(new List<string> { _containerId });
			alive                       = states.Count > 0 && states[0].Running;
			if (states.Count == 0)
			{
				_log.Verbose($"[docker] Inspect found no container {_containerId}");
			}
		}
		return Task.FromResult(alive);
	}

	// Returns the container's combined stdout/stderr so a startup crash is visible to the user.
	public async Task<string> GetLogsAsync(CancellationToken cancellationToken)
	{
		string logs = string.Empty;
		if (_containerId != null)
		{
			(int exitCode, string stdout, string stderr) = await ContainerCli.RunAsync(new List<string> { "logs", _containerId }, cancellationToken);
			logs = exitCode == 0 ? $"{stdout}{stderr}"
				: _throwaway ? "(a -p run's container removes itself when its agent exits, so its log is gone; run beast without -p to see it)"
				: $"(failed to read container logs: {stderr.Trim()})";
		}
		return logs;
	}

	// Stops the container started or reconnected by StartAsync. It is kept, with whatever was installed
	// in it, for the next launch here to reconnect to; remove deletes it too (after /finish, when the
	// worktree it served is gone). A throwaway container is removed by name in one forced call, which
	// kills the agent: a -p run keeps nothing for it to save.
	public Task StopAsync(bool remove)
	{
		if (_throwaway)
		{
			RemoveThrowaway();
		}
		else if (_containerId != null)
		{
			string id = _containerId;
			(int stopExit, _, string stopError) = ContainerCli.Run(new List<string> { "stop", "-t", "15", id });
			if (stopExit == 0)
			{
				_log.Verbose($"[docker] Container stopped: {id}");
				if (remove)
				{
					(int removeExit, _, string removeError) = ContainerCli.Run(new List<string> { "rm", id });
					if (removeExit == 0)
					{
						_log.Verbose($"[docker] Container removed: {id}");
					}
					else
					{
						_log.Error($"[docker] Error removing container: {removeError.Trim()}");
					}
				}
			}
			else
			{
				_log.Error($"[docker] Error stopping container: {stopError.Trim()}");
			}
		}
		return Task.CompletedTask;
	}

	// By name, so a container whose id the launch never read (cancelled mid-run) goes too. A failed removal is an
	// error only when the container is still there: it fails too when the container already removed itself (--rm).
	private void RemoveThrowaway()
	{
		if (_name.Length > 0)
		{
			(int removeExit, _, string removeError) = ContainerCli.Run(new List<string> { "rm", "--force", _name });
			if (removeExit == 0)
			{
				_log.Verbose($"[docker] Container removed: {_name}");
			}
			else if (Inspect(new List<string> { _name }).Count > 0)
			{
				_log.Error($"[docker] Error removing container {_name}: {removeError.Trim()}");
			}
		}
	}

	public void Dispose()
	{
	}
}