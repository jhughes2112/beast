using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;


// Tracks availability (rate-limit, down-timer) for a single model config ID.
// Shared across all per-session LlmService instances for the same model so that a
// rate-limit discovered by one session is immediately visible to others.
//
// Stored as UTC ticks accessed through Interlocked: DateTimeOffset is a multiword struct, and a
// bare field read racing a write can tear. ExtendBackoff is the only way failure paths push the
// time FORWARD — monotonic, so competing responses can never replace a long backoff with a
// shorter one — while the setter remains a raw write for the deliberate shortenings (reset).
public class ModelAvailability
{
	private long _availableAtUtcTicks;

	public DateTimeOffset AvailableAt
	{
		get
		{
			return new DateTimeOffset(Interlocked.Read(ref _availableAtUtcTicks), TimeSpan.Zero);
		}

		set
		{
			Interlocked.Exchange(ref _availableAtUtcTicks, value.UtcTicks);
		}
	}

	public bool IsDown
	{
		get
		{
			return Interlocked.Read(ref _availableAtUtcTicks) == DateTimeOffset.MaxValue.UtcTicks;
		}
	}

	// Moves the backoff deadline forward to `until` unless it is already later.
	public void ExtendBackoff(DateTimeOffset until)
	{
		long target = until.UtcTicks;
		for (; ; )
		{
			long current = Interlocked.Read(ref _availableAtUtcTicks);
			if (current >= target)
			{
				return;
			}

			if (Interlocked.CompareExchange(ref _availableAtUtcTicks, target, current) == current)
			{
				return;
			}
		}
	}
}

// What has been learned about one endpoint by probing it, shared by every service that talks to it
// so each probe is paid once per endpoint — not once per conversation, rehydrate, or summarizer
// stage, each of which builds its protocol state afresh.
public class EndpointFacts
{
	// The Responses token-count route under /responses that answered (OpenAI's /input_tokens/count
	// or Meta's /input_tokens), NoCountRoute when neither exists, empty until one has been tried.
	public const string NoCountRoute = "none";

	private string _responsesCountRoute = string.Empty;

	public string ResponsesCountRoute
	{
		get
		{
			return Volatile.Read(ref _responsesCountRoute);
		}
	}

	public void RecordResponsesCountRoute(string route)
	{
		Volatile.Write(ref _responsesCountRoute, route);
	}
}

// Registry of model configs, per-endpoint protocol detection, and per-model availability.
// Creates fresh per-session LlmService instances — protocol conversation state is NOT shared.
// Only availability (rate-limits, down-timers) is shared across sessions using the same model.
public class LlmRegistry
{
	// Replaced wholesale by LoadFromConfigs (a reference swap, so /reload never exposes a
	// half-filled set to sessions that are reading concurrently); entries may be rewritten in
	// place by ProbeEndpointsAsync's localhost fallback.
	private Dictionary<string, LlmModel> _models = new(StringComparer.OrdinalIgnoreCase);

	// Keyed by endpoint URL. Populated by ProbeEndpointsAsync; never cleared on reload so
	// expensive probes survive /reload. Unknown entries mean the endpoint was unreachable.
	// Concurrent: read by every session handler while startup/reload probes write.
	private readonly ConcurrentDictionary<string, DetectedProtocol> _probeCache = new(StringComparer.OrdinalIgnoreCase);

	// Keyed by model config ID. Populated on demand; never cleared so availability state
	// (rate-limit timers, permanently-down flags) survives /reload and session restarts.
	// Concurrent: parallel handlers race GetOrCreateAvailability, and a plain dictionary could
	// hand two of them DIFFERENT availability objects for the same model.
	private readonly ConcurrentDictionary<string, ModelAvailability> _availability = new(StringComparer.OrdinalIgnoreCase);

	// Keyed by endpoint URL, like _probeCache, and likewise never cleared: what a probe taught us about
	// an endpoint's routes survives /reload.
	private readonly ConcurrentDictionary<string, EndpointFacts> _endpointFacts = new(StringComparer.OrdinalIgnoreCase);

	// Last model the user explicitly picked (via /model) per role, in-memory for this run. New
	// sessions and services for the role prefer it — but only while it can actually serve; a
	// down or backing-off sticky choice falls through to the ranked list rather than blocking
	// fresh work on a model the system already routed around.
	private readonly ConcurrentDictionary<string, string> _rolePreferredModel = new(StringComparer.OrdinalIgnoreCase);

	// Captured by LoadFromConfigs so a reasoning change learned mid-run (or asked for with /effort)
	// can be written back to disk. Null only before the first load, which nothing outruns.
	private SettingsService? _settings;

	public LlmRegistry()
	{
	}

	// Applies a durable reasoning change for one model and persists it.
	//
	// The live ModelConfig is edited IN PLACE rather than swapped for a new one. Every session, and
	// every protocol instance inside it, holds this same object: mutating it is what makes /effort
	// take hold on the next turn everywhere the model is in use, which is the point — the setting
	// belongs to the model, not to the session or role that happened to change it. Both fields are
	// single writes of atomic types, so a session reading one mid-write sees the old value or the
	// new one, never a torn one.
	//
	// A model with no settings entry (a manual provider defined outside the user file) still gets
	// the in-memory change; only the write is skipped. Returns what actually happened so callers
	// can say so rather than promising a save that did not occur.
	public bool UpdateModelReasoning(string configId, string? effort, bool? summaries, bool? retainReasoning)
	{
		if (!_models.TryGetValue(configId, out LlmModel? model))
		{
			return false;
		}

		if (effort != null)
		{
			model.Config.ReasoningEffort = effort;
		}

		if (summaries.HasValue)
		{
			model.Config.ReasoningSummaries = summaries.Value;
		}

		if (retainReasoning.HasValue)
		{
			model.Config.RetainReasoning = retainReasoning.Value;
		}

		return _settings != null && _settings.SaveModelReasoning(configId, effort, summaries, retainReasoning);
	}

	// The ModelCapabilitySink handed to every service this registry builds. Swallows nothing: a fact
	// learned from a provider that could not be written down is worth a line on stderr, because the
	// next run will pay to learn it again. The image cap is applied in place for the same reason the
	// reasoning fields are (see UpdateModelReasoning): every session on the model holds this config.
	private void ApplyLearnedCapability(string configId, string? effort, bool? summaries, bool? retainReasoning, int? maxImages)
	{
		bool saved = true;
		if (effort != null || summaries.HasValue || retainReasoning.HasValue)
		{
			saved = UpdateModelReasoning(configId, effort, summaries, retainReasoning);
		}

		if (maxImages.HasValue && _models.TryGetValue(configId, out LlmModel? model))
		{
			model.Config.MaxImages = maxImages.Value;
			saved                  = saved && _settings != null && _settings.SaveModelMaxImages(configId, maxImages.Value);
		}

		if (!saved)
		{
			Console.Error.WriteLine($"[LlmRegistry] '{configId}': model capability learned at runtime could not be saved; it applies for this run only.");
		}
	}

	// Last successfully fetched catalog per auto endpoint (keyed by configured baseUrl). Never
	// cleared: an endpoint that is down during a reload keeps serving its last-known catalog so
	// its models stay usable instead of vanishing because of a transient outage.
	private readonly ConcurrentDictionary<string, List<DiscoveredModel>> _catalogCache = new(StringComparer.OrdinalIgnoreCase);

	// The file the catalogs are kept in across runs (CatalogStore), "" to keep them in memory only. With a saved catalog, a start
	// waits this long for the fresh one, then serves the saved one and lets the fetch finish behind it.
	private       string _catalogPath        = string.Empty;
	private const int    kSavedCatalogWaitMs = 5000;

	// Keeps the catalogs in this file across runs, and takes the saved ones now as the last-known catalogs.
	public void UseCatalogStore(string path)
	{
		_catalogPath = path;
		foreach ((string baseUrl, List<DiscoveredModel> models) in CatalogStore.Load(path))
		{
			_catalogCache.TryAdd(baseUrl, models);
		}
	}

	private void SaveCatalog(string baseUrl, List<DiscoveredModel> models)
	{
		if (_catalogPath.Length > 0)
		{
			CatalogStore.Save(_catalogPath, new Dictionary<string, List<DiscoveredModel>> { [baseUrl] = models });
		}
	}

	// The fetch's catalog, or the saved one when there is one and the fetch is still running after kSavedCatalogWaitMs. Fresh is
	// false for the saved one; the fetch then records its catalog when it ends, for the next start and the next /config.
	private async Task<(List<DiscoveredModel> Models, string Error, bool Fresh)> FetchOrSavedAsync(string baseUrl, Task<(List<DiscoveredModel> Models, string Error)> fetch, CancellationToken ct)
	{
		(List<DiscoveredModel> Models, string Error, bool Fresh) result;
		if (_catalogCache.TryGetValue(baseUrl, out List<DiscoveredModel>? saved) && await Task.WhenAny(fetch, Task.Delay(kSavedCatalogWaitMs, ct)) != fetch)
		{
			Console.Error.WriteLine($"[LlmRegistry] {baseUrl}: catalog fetch still running; using the saved catalog while it finishes.");
			_      = RecordWhenFetchedAsync(baseUrl, fetch);
			result = (saved, string.Empty, false);
		}
		else
		{
			(List<DiscoveredModel> models, string error) = await fetch;
			result = (models, error, true);
		}

		return result;
	}

	private async Task RecordWhenFetchedAsync(string baseUrl, Task<(List<DiscoveredModel> Models, string Error)> fetch)
	{
		try
		{
			(List<DiscoveredModel> models, string error) = await fetch;
			if (error.Length == 0 && models.Count > 0)
			{
				_catalogCache[baseUrl] = models;
				SaveCatalog(baseUrl, models);
				Console.Error.WriteLine($"[LlmRegistry] {baseUrl}: the late catalog arrived and is saved; it applies from the next reload.");
			}
		}
		catch (OperationCanceledException)
		{
		}
	}

	// Loads manually-configured models from settings. Call this first, then LoadAutoProvidersAsync,
	// then ExpandRoleWildcards, then ProbeEndpointsAsync. Models already in _availability keep
	// their existing down/rate-limit state across reloads.
	public void LoadFromConfigs(SettingsService settings, RoleService roles)
	{
		// Held for the durable writes made later by UpdateModelReasoning. LoadFromConfigs is the
		// documented first call, so nothing can reach that path before this is set.
		_settings = settings;

		// Build aside and publish with one reference swap, so a session picking a model during a
		// /reload sees the complete old set or the complete new one — never an empty dictionary.
		Dictionary<string, LlmModel> fresh = new(StringComparer.OrdinalIgnoreCase);

		foreach (ProviderConfig provider in settings.Settings.Providers)
		{
			foreach (ModelConfig modelConfig in provider.Models)
			{
				if (!modelConfig.Enabled)
				{
					continue;
				}

				// Settled here, once: its options (stated in settings, else its protocol's words) and its
				// setting as none or one of them, so no reader downstream has to know what blank meant.
				ReasoningEffort.Settle(modelConfig, ModelCatalog.ProtocolEfforts(provider.BaseUrl));

				// A decisions-only model is called on /v1/systemone, whatever chat route the provider names.
				string endpoint = OutputModality.DecisionsOnly(modelConfig.Output)
					? ModelCatalog.DecisionEndpoint(provider.BaseUrl)
					: provider.BaseUrl.TrimEnd('/');

				LlmModel model        = new LlmModel(modelConfig.Id, endpoint, provider.ApiKey, modelConfig.Extras, modelConfig.Headers, modelConfig);
				fresh[modelConfig.Id] = model;
			}
		}
		_models = fresh;
	}

	// Discovers each auto endpoint's catalog and registers the settings-enabled models from it.
	// Settings values always beat discovered ones; discovery fills everything else. An enabled
	// model missing from a live catalog (and absent from the cache) is temporarily disabled for
	// this run — logged, skipped, and never rewritten on disk, because a vanished model may be a
	// transient server state the user did not intend as "disabled".
	public async Task LoadAutoProvidersAsync(SettingsService settings, CancellationToken ct)
	{
		// Every catalog is asked for at once: each subscription's is a CLI to start, and one after another
		// they added up to a long wait before any session appeared. Results still apply in settings order.
		List<(AutoProviderConfig Provider, Task<(List<DiscoveredModel> Models, string Error)> Fetch)> fetches = new List<(AutoProviderConfig, Task<(List<DiscoveredModel>, string)>)>();
		foreach (AutoProviderConfig provider in settings.Settings.Auto)
		{
			if (string.IsNullOrWhiteSpace(provider.BaseUrl) || provider.Models.Count == 0)
			{
				continue;
			}

			fetches.Add((provider, WatchedFetchAsync(provider.BaseUrl, provider.ApiKey, ct)));
		}

		foreach ((AutoProviderConfig provider, Task<(List<DiscoveredModel> Models, string Error)> fetch) in fetches)
		{
			(List<DiscoveredModel> discovered, string error, bool fresh) = await FetchOrSavedAsync(provider.BaseUrl, fetch, ct);
			if (ClaudeCode.IsEndpoint(provider.BaseUrl))
			{
				_ = ClaudeCode.UpdateInBackgroundAsync(ct);
			}

			// The saved catalog is already the cache's; only a fresh one is recorded.
			if (error.Length == 0 && discovered.Count > 0)
			{
				if (fresh)
				{
					_catalogCache[provider.BaseUrl] = discovered;
					SaveCatalog(provider.BaseUrl, discovered);
					settings.CorrectEfforts(provider.BaseUrl, discovered);
				}
			}
			else if (_catalogCache.TryGetValue(provider.BaseUrl, out List<DiscoveredModel>? cached))
			{
				Console.Error.WriteLine($"[LlmRegistry] {provider.BaseUrl}: catalog fetch failed ({error}); using last-known catalog.");
				discovered = cached;
			}
			else
			{
				Console.Error.WriteLine($"[LlmRegistry] {provider.BaseUrl}: catalog fetch failed ({error}); its models are temporarily disabled.");
				continue;
			}

			string                       chatEndpoint = ModelCatalog.NormalizeRequestEndpoint(provider.BaseUrl);
			Dictionary<string, LlmModel> updated      = new(_models, StringComparer.OrdinalIgnoreCase);
			foreach (AutoModelConfig enabled in provider.Models)
			{
				// A disabled entry keeps its overrides on disk but registers nothing.
				if (!enabled.Enabled)
				{
					continue;
				}

				DiscoveredModel? found = null;
				foreach (DiscoveredModel d in discovered)
				{
					if (string.Equals(d.Id, enabled.Id, StringComparison.OrdinalIgnoreCase))
					{
						found = d;
						break;
					}
				}

				if (found == null)
				{
					Console.Error.WriteLine($"[LlmRegistry] {provider.BaseUrl}: enabled model '{enabled.Id}' is not in the catalog; temporarily disabled.");
					continue;
				}

				// Manual providers win an id collision: they are the deliberate, fully-specified tier.
				if (updated.ContainsKey(enabled.Id))
				{
					continue;
				}

				// A decisions-only model shares the endpoint's api root but answers on /systemone, not chat.
				ModelConfig config   = BuildModelConfig(enabled, found);
				string      endpoint = OutputModality.DecisionsOnly(config.Output) ? ModelCatalog.DecisionEndpoint(provider.BaseUrl) : chatEndpoint;

				updated[enabled.Id] = new LlmModel(enabled.Id, endpoint, provider.ApiKey,
					enabled.Extras ?? new List<System.Text.Json.Nodes.JsonObject>(), enabled.Headers ?? new List<System.Text.Json.Nodes.JsonObject>(),
					config);
			}
			_models = updated;
		}
	}

	// One endpoint's catalog fetch, named in the container log while it runs long: a subscription's catalog starts its CLI, and
	// a CLI that stalls holds up the whole start.
	private static async Task<(List<DiscoveredModel> Models, string Error)> WatchedFetchAsync(string baseUrl, string apiKey, CancellationToken ct)
	{
		using Watchdog.Scope watched = Watchdog.Watch($"catalog fetch from {baseUrl}", Watchdog.kQuick);
		return await ModelCatalog.FetchAsync(baseUrl, apiKey, ct);
	}

	// A service for settings that are not saved yet, to try them against the endpoint. Everything it
	// touches is its own: a failure must not mark the real model down, and what it learns from a refusal
	// must not be written over settings the user has not accepted. The protocol is left to probe, which
	// is what applies the localhost fallback. A decisions-only model has no chat call to try, so it gets
	// no service and no error; a model missing from the catalog gets the error.
	public (LlmService? Service, string Error) CreateTrialService(string baseUrl, string apiKey, AutoModelConfig candidate)
	{
		DiscoveredModel? found = null;
		foreach (DiscoveredModel d in CachedCatalog(baseUrl) ?? new List<DiscoveredModel>())
		{
			if (string.Equals(d.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
			{
				found = d;
			}
		}

		LlmService? service = null;
		string      error   = found == null ? $"'{candidate.Id}' is not in the catalog of {baseUrl}." : string.Empty;
		if (found != null)
		{
			ModelConfig config = BuildModelConfig(candidate, found);
			if (!OutputModality.DecisionsOnly(config.Output))
			{
				string   endpoint = ModelCatalog.NormalizeRequestEndpoint(baseUrl);
				LlmModel model    = new LlmModel(candidate.Id, endpoint, apiKey,
					candidate.Extras ?? new List<System.Text.Json.Nodes.JsonObject>(), candidate.Headers ?? new List<System.Text.Json.Nodes.JsonObject>(), config);
				service = new LlmService(model, DetectedProtocol.Unknown, new ModelAvailability(), GetOrCreateEndpointFacts(endpoint), new List<string> { candidate.Id },
					(id, effort, summaries, retainReasoning, maxImages) => { });
			}
		}
		return (service, error);
	}

	// Merges one enabled model's persisted overrides over its discovered catalog entry. The rule
	// is absolute: any value present in settings wins; discovery fills the rest; genuinely unknown
	// fields fall to conservative defaults (window 32768, cost 0, text-only).
	private static ModelConfig BuildModelConfig(AutoModelConfig enabled, DiscoveredModel found)
	{
		int window = enabled.ContextWindow > 0 ? enabled.ContextWindow : found.ContextWindow;
		if (window <= 0)
		{
			window = 32768;
			Console.Error.WriteLine($"[LlmRegistry] '{enabled.Id}': context window unknown; defaulting to {window}. Set it in /config or settings.json.");
		}

		CostConfig cost = enabled.Cost ?? new CostConfig
		{
			Input      = found.CostInput > 0 ? found.CostInput : 0m,
			Output     = found.CostOutput > 0 ? found.CostOutput : 0m,
			CacheRead  = found.CostCacheRead > 0 ? found.CostCacheRead : 0m,
			CacheWrite = 0m
		};

		List<string> input = enabled.Modalities ?? found.Modalities ?? new List<string> { "text" };

		// Outputs are discovered, never overridden: they decide the protocol, and a catalog that
		// declares nothing is a text model.
		List<string> output = found.Outputs ?? new List<string> { OutputModality.Text };

		ModelConfig config = new ModelConfig
		{
			Id              = enabled.Id,
			Name            = string.IsNullOrEmpty(found.Name) ? enabled.Id : found.Name,
			Enabled         = true,
			ContextWindow   = window,
			MaxOutputTokens = enabled.MaxOutputTokens > 0 ? enabled.MaxOutputTokens : found.MaxOutputTokens,
			ReasoningEffort = enabled.ReasoningEffort,
			// The options are discovered, never overridden: they are what the endpoint takes.
			ReasoningEfforts      = found.Efforts,
			EffortsListed         = found.EffortsListed,
			DefaultEffort         = found.DefaultEffort,
			ThinkingRequired      = found.ThinkingRequired,
			ReasoningSummaries    = enabled.ReasoningSummaries,
			RetainReasoning       = enabled.RetainReasoning,
			MaxImages             = enabled.MaxImages,
			RequestTimeoutSeconds = enabled.RequestTimeoutSeconds,
			Seed                  = enabled.Seed,
			Temperature           = enabled.Temperature,
			TopP                  = enabled.TopP,
			TopK                  = enabled.TopK,
			MinP                  = enabled.MinP,
			FrequencyPenalty      = enabled.FrequencyPenalty,
			PresencePenalty       = enabled.PresencePenalty,
			RepetitionPenalty     = enabled.RepetitionPenalty,
			Cost                  = cost,
			Input                 = input,
			Output                = output
		};
		// A blank setting settles into the model's default, so an auto model nobody has configured still
		// reasons rather than silently running with thinking off; one it does not offer does too.
		ReasoningEffort.Settle(config, ReasoningEffort.StandardWords());
		return config;
	}

	// Expand '*' in role model lists to all registered model IDs at that position. Called once
	// after BOTH the manual and auto tiers are loaded — expansion consumes the '*' marker, so
	// running it between the tiers would leave auto models out of every wildcard role.
	// RoleService republishes replacement Role objects, so no published list is ever mutated in
	// place under a handler that is enumerating it.
	public void ExpandRoleWildcards(RoleService roles)
	{
		List<(string Id, List<string> Outputs)> all = new List<(string Id, List<string> Outputs)>();
		foreach ((string id, LlmModel model) in _models)
		{
			all.Add((id, model.Config.Output));
		}

		roles.ExpandModelWildcards(all);
	}

	// Records a catalog fetched outside a load (the /config picker), so a model enabled from it is
	// known, outputs included, before the reload that registers it.
	public void RecordCatalog(string baseUrl, List<DiscoveredModel> models)
	{
		_catalogCache[baseUrl] = models;
		SaveCatalog(baseUrl, models);
	}

	// True when the model produces what the role needs. Every path that walks a role's models checks
	// this, so an explicitly listed model of the wrong kind is skipped rather than called.
	private static bool ServesRole(LlmModel model, Role role)
	{
		return OutputModality.Produces(model.Config.Output, role.Produces);
	}

	// True when at least one model is registered (manual or auto). Read at startup to decide
	// whether to prompt the client's /config picker — with zero models nothing can run.
	public bool HasModels
	{
		get
		{
			return _models.Count > 0;
		}
	}

	// The last-known catalog for an endpoint, or null when it has never been fetched this run.
	public List<DiscoveredModel>? CachedCatalog(string baseUrl)
	{
		_catalogCache.TryGetValue(baseUrl, out List<DiscoveredModel>? cached);
		return cached;
	}

	// Probes any endpoint not yet in _probeCache to detect its protocol.
	// On the docker-internal→localhost fallback, rewrites the stored LlmModel endpoints so
	// subsequent service creation uses the effective URL without re-probing.
	// Safe to call multiple times: already-probed endpoints are skipped.
	public async Task ProbeEndpointsAsync(CancellationToken ct)
	{
		// Collect unique endpoints that haven't been probed yet.
		Dictionary<string, (string apiKey, List<string> modelIds)> unprobed = new(StringComparer.OrdinalIgnoreCase);
		foreach ((string modelId, LlmModel model) in _models)
		{
			// A decisions-only endpoint speaks no chat protocol; there is nothing to detect.
			if (OutputModality.DecisionsOnly(model.Config.Output))
			{
				continue;
			}

			string ep = model.Endpoint;
			if (_probeCache.ContainsKey(ep))
			{
				continue;
			}

			if (!unprobed.ContainsKey(ep))
			{
				unprobed[ep] = (model.ApiKey, new List<string>());
			}

			unprobed[ep].modelIds.Add(modelId);
		}

		// Kick off all the probes simultaneously, so they all happen in parallel.
		Dictionary<string, Task<(DetectedProtocol, string)>> detectionTasks = new Dictionary<string, Task<(DetectedProtocol, string)>>();
		foreach ((string originalEndpoint, _) in unprobed)
		{
			detectionTasks.Add(originalEndpoint, ProtocolProxy.ProbeEndpointAsync(originalEndpoint, ct));
		}
		foreach ((string originalEndpoint, (string _, List<string> modelIds)) in unprobed)
		{
			Console.WriteLine($"Probing {originalEndpoint}");
			(DetectedProtocol detected, string effectiveEndpoint) = await detectionTasks[originalEndpoint];
			Console.WriteLine($"Probed {originalEndpoint} -> protocol={detected}, effective={effectiveEndpoint}");
			_probeCache[originalEndpoint] = detected;

			if (effectiveEndpoint != originalEndpoint)
			{
				// Localhost fallback fired: rewrite stored models to the effective endpoint and
				// cache it separately so future models at the same URL match immediately. The
				// rewrite goes through a copy-and-swap so concurrent readers of _models never see
				// a dictionary being mutated.
				_probeCache[effectiveEndpoint]       = detected;
				Dictionary<string, LlmModel> updated = new(_models, StringComparer.OrdinalIgnoreCase);
				foreach (string modelId in modelIds)
				{
					if (updated.TryGetValue(modelId, out LlmModel? old))
					{
						updated[modelId] = new LlmModel(old.ConfigId, effectiveEndpoint, old.ApiKey, old.Extras, old.Headers, old.Config);
					}
				}
				_models = updated;
			}
		}
	}

	// Creates a fresh LlmService for the best available model in the role.
	// Each call returns a new instance with its own ProtocolProxy — protocol conversation state
	// is never shared between sessions. The returned service's availability object IS shared
	// so rate-limits discovered by one session affect model selection for others.
	// Returns null if no suitable model is available (all down, context too small, or no role).
	// withoutReasoning strips the model's thinking budget for this service only, for callers whose
	// work is a transformation rather than a decision.
	// conferredSeed is the seed of the session this call works for (see SeedOf). A model with no seed of its own
	// takes it, so a seeded run stays seeded through the roles it calls.
	public LlmService? CreateService(Role? role, string preferredModelId, int minContextRequired, bool withoutReasoning, long? conferredSeed = null)
	{
		if (role == null)
		{
			return null;
		}

		LlmModel? model = PickModel(role, preferredModelId, minContextRequired);
		if (model == null)
		{
			return null;
		}

		DetectedProtocol protocol = DetectedProtocol.Unknown;
		_probeCache.TryGetValue(model.Endpoint, out protocol);
		model = Seeded(model, protocol, conferredSeed);
		if (withoutReasoning || role.NoReasoning)
		{
			model = model.WithoutReasoning();
		}
		// The fallback list is the role's list narrowed to models that serve it, so falling back can
		// never land on a model of the wrong kind.
		return new LlmService(model, protocol, GetOrCreateAvailability(model.ConfigId), GetOrCreateEndpointFacts(model.Endpoint), ModelIdsServing(role), ApplyLearnedCapability);
	}

	// The seed of the whole run, from Beast's --seed (the agent's /force-seed); null when none is forced. It wins over every
	// model's own seed, so one number decides the sampling of every conversation whose protocol takes a seed.
	private long? _forcedSeed;

	public void ForceSeed(long seed)
	{
		_forcedSeed = seed;
	}

	// The seed a session runs under: the forced one, else its own model's when that protocol takes one, else the one
	// conferred on it.
	public long? SeedOf(Session session)
	{
		long? seed = null;
		if (_models.TryGetValue(session.Model, out LlmModel? model) && model.Config.Seed.HasValue)
		{
			DetectedProtocol protocol = DetectedProtocol.Unknown;
			_probeCache.TryGetValue(model.Endpoint, out protocol);
			if (ProtocolProxy.TakesSeed(protocol))
			{
				seed = model.Config.Seed;
			}
		}
		return _forcedSeed ?? seed ?? session.Data.ConferredSeed;
	}

	// The model with the seed it samples under, when its protocol takes one: the forced seed, else its own, else the
	// conferred one.
	private LlmModel Seeded(LlmModel model, DetectedProtocol protocol, long? conferredSeed)
	{
		if (!ProtocolProxy.TakesSeed(protocol))
		{
			return model;
		}
		if (_forcedSeed.HasValue)
		{
			return model.WithSeed(_forcedSeed.Value);
		}
		return conferredSeed.HasValue && !model.Config.Seed.HasValue ? model.WithSeed(conferredSeed.Value) : model;
	}

	// Builds a service for the next model below the current one in its role list — the automatic equivalent
	// of the user typing /model <next> after a model is sustained-rate-limited. Resumes just past the current
	// model and skips any that is gone, too small, or itself down/backing off, so the fallback lands on one
	// that can serve now. Past the end it wraps to the models above the current one: a session the user moved
	// down the list (/model) otherwise died on its last model with a healthy one above it. tried holds the
	// models the caller already left this turn, which are skipped, so two failing models never hand the turn
	// back and forth. The new service carries the same list, so it can fall back again. Returns null when
	// the list is exhausted, at which point the caller surfaces the failure.
	// withoutReasoning carries the caller's intent across the switch, exactly as CreateService takes it.
	// Compaction asks for a quiet model and then falls back when one is rate-limited or too small; without
	// this the replacement thought again, spending the summary's output budget on deliberation nobody reads.
	// A seeded model has no fallback: a different model could only produce a different run.
	public LlmService? CreateFallbackService(LlmService current, int minContextRequired, bool withoutReasoning, HashSet<string> tried)
	{
		if (current.Seeded)
		{
			return null;
		}

		IReadOnlyList<string> modelIds = current.RoleModelIds;
		DateTimeOffset        now      = DateTimeOffset.UtcNow;

		int start = 0;
		for (int i = 0; i < modelIds.Count; i++)
		{
			if (string.Equals(modelIds[i], current.Model.ConfigId, StringComparison.OrdinalIgnoreCase))
			{
				start = i + 1;
				break;
			}
		}

		for (int step = 0; step < modelIds.Count; step++)
		{
			string modelId = modelIds[(start + step) % modelIds.Count];
			if (string.Equals(modelId, current.Model.ConfigId, StringComparison.OrdinalIgnoreCase) || tried.Contains(modelId))
			{
				continue;
			}

			if (!_models.TryGetValue(modelId, out LlmModel? model))
			{
				continue;
			}

			if (_availability.TryGetValue(modelId, out ModelAvailability? avail) && (avail.IsDown || avail.AvailableAt > now))
			{
				continue;
			}

			if (model.Config.ContextWindow <= minContextRequired)
			{
				continue;
			}

			DetectedProtocol protocol = DetectedProtocol.Unknown;
			_probeCache.TryGetValue(model.Endpoint, out protocol);
			if (withoutReasoning)
			{
				model = model.WithoutReasoning();
			}

			return new LlmService(model, protocol, GetOrCreateAvailability(modelId), GetOrCreateEndpointFacts(model.Endpoint), modelIds, ApplyLearnedCapability);
		}

		return null;
	}

	// Creates a fresh LlmService for a specific model ID regardless of role ordering.
	// Used by tests that need to exercise a particular model directly. Its model list is just that one
	// model, so the service never falls back — the test exercises exactly that model.
	public LlmService? CreateServiceById(string modelId, int minContextRequired, long? conferredSeed = null)
	{
		if (!_models.TryGetValue(modelId, out LlmModel? model))
		{
			return null;
		}

		if (model.Config.ContextWindow <= minContextRequired)
		{
			return null;
		}

		ModelAvailability avail = GetOrCreateAvailability(modelId);
		if (avail.IsDown)
		{
			return null;
		}

		DetectedProtocol protocol = DetectedProtocol.Unknown;
		_probeCache.TryGetValue(model.Endpoint, out protocol);
		model = Seeded(model, protocol, conferredSeed);
		return new LlmService(model, protocol, avail, GetOrCreateEndpointFacts(model.Endpoint), new List<string> { modelId }, ApplyLearnedCapability);
	}

	// Returns the best available model for the role without creating a service.
	// Use when only the model config (name, context window, etc.) is needed.
	public LlmModel? GetModelForRole(Role? role, string preferredModelId, int minContextRequired)
	{
		return PickModel(role, preferredModelId, minContextRequired);
	}

	// Returns the registered model for a config ID, or null if it is not enabled/known.
	public LlmModel? GetModel(string configId)
	{
		_models.TryGetValue(configId, out LlmModel? model);
		return model;
	}

	// Returns the role's models filtered to those currently registered (enabled in settings) that
	// produce what the role needs.
	public List<string> GetEnabledModelsForRole(Role role)
	{
		List<string> enabled = new List<string>();
		foreach (string configId in role.Models)
		{
			if (_models.TryGetValue(configId, out LlmModel? model) && ServesRole(model, role))
			{
				enabled.Add(configId);
			}
		}
		return enabled;
	}

	// The role's list in order, keeping unregistered ids (they may come back on a reload) but never a
	// registered model of the wrong kind.
	private List<string> ModelIdsServing(Role role)
	{
		List<string> ids = new List<string>();
		foreach (string configId in role.Models)
		{
			if (!_models.TryGetValue(configId, out LlmModel? model) || ServesRole(model, role))
			{
				ids.Add(configId);
			}
		}
		return ids;
	}

	// For a role answered outside the chat loop (a decisions role): its models in preference order,
	// those that can serve now first and those still backing off after, permanently down ones left out.
	public List<LlmModel> ModelsForRole(Role role)
	{
		List<LlmModel> ready      = new List<LlmModel>();
		List<LlmModel> backingOff = new List<LlmModel>();
		DateTimeOffset now        = DateTimeOffset.UtcNow;
		foreach (string configId in role.Models)
		{
			if (!_models.TryGetValue(configId, out LlmModel? model) || !ServesRole(model, role))
			{
				continue;
			}

			if (_availability.TryGetValue(configId, out ModelAvailability? avail))
			{
				if (avail.IsDown)
				{
					continue;
				}

				if (avail.AvailableAt > now)
				{
					backingOff.Add(model);
					continue;
				}
			}
			ready.Add(model);
		}
		ready.AddRange(backingOff);
		return ready;
	}

	// Returns 0 if any model in the role is available right now, the smallest remaining
	// rate-limit wait when all live models are backing off, and long.MaxValue only when
	// every model in the role is permanently down.
	public long GetMillisecondsUntilAvailable(Role role)
	{
		long           best = long.MaxValue;
		DateTimeOffset now  = DateTimeOffset.UtcNow;
		foreach (string cid in role.Models)
		{
			if (!_models.TryGetValue(cid, out LlmModel? model) || !ServesRole(model, role))
			{
				continue;
			}

			if (!_availability.TryGetValue(cid, out ModelAvailability? avail))
			{
				return 0;
			}

			if (avail.IsDown)
			{
				continue;
			}

			long wait = (long)(avail.AvailableAt - now).TotalMilliseconds;
			if (wait <= 0)
			{
				return 0;
			}

			if (wait < best)
			{
				best = wait;
			}
		}
		return best;
	}

	// Resets all availability state — called on /reload so transient failures are retried.
	public void ResetAllAvailability()
	{
		foreach (ModelAvailability avail in _availability.Values)
		{
			avail.AvailableAt = DateTimeOffset.MinValue;
		}
	}

	// Resets availability for a single model — call on /model so the user can force a retry.
	public void ResetAvailability(string configId)
	{
		if (_availability.TryGetValue(configId, out ModelAvailability? avail))
		{
			avail.AvailableAt = DateTimeOffset.MinValue;
		}
	}

	// Resets availability for every model in a role — a human answering an all-models-failed
	// alert is asking for the whole list to be tried again, not just the model that failed last.
	public void ResetRoleAvailability(Role role)
	{
		foreach (string configId in role.Models)
		{
			ResetAvailability(configId);
		}
	}

	private LlmModel? PickModel(Role? role, string preferredModelId, int minContextRequired)
	{
		if (role == null)
		{
			return null;
		}

		// Try the preferred model first if it is in the role's list and not permanently down. A
		// temporary backoff does NOT disqualify it: an explicitly chosen model waits out its rate
		// limit rather than being silently swapped for a different one. Membership is checked
		// case-insensitively — ids come from two user-edited files (roles.json, settings.json)
		// whose casing can disagree, and an ordinal mismatch here silently discarded the choice.
		if (!string.IsNullOrEmpty(preferredModelId))
		{
			bool inRole = false;
			foreach (string id in role.Models)
			{
				if (string.Equals(id, preferredModelId, StringComparison.OrdinalIgnoreCase))
				{
					inRole = true;
					break;
				}
			}
			if (inRole && _models.TryGetValue(preferredModelId, out LlmModel? preferred) && ServesRole(preferred, role))
			{
				bool down = _availability.TryGetValue(preferredModelId, out ModelAvailability? pa) && pa.IsDown;
				if (!down && preferred.Config.ContextWindow > minContextRequired)
				{
					return preferred;
				}
			}
		}

		DateTimeOffset now = DateTimeOffset.UtcNow;

		// Sticky per-role preference: the model the user last picked (via /model) for this role is
		// tried before the ranked list — but only while it is in the role, fits, and can serve
		// right now. A busy or failed sticky choice falls through instead of blocking new work.
		if (string.IsNullOrEmpty(preferredModelId) && _rolePreferredModel.TryGetValue(role.Name, out string? sticky))
		{
			bool stickyInRole = false;
			foreach (string id in role.Models)
			{
				if (string.Equals(id, sticky, StringComparison.OrdinalIgnoreCase))
				{
					stickyInRole = true;
					break;
				}
			}
			if (stickyInRole && _models.TryGetValue(sticky, out LlmModel? stickyModel) && ServesRole(stickyModel, role) && stickyModel.Config.ContextWindow > minContextRequired)
			{
				bool serviceable = true;
				if (_availability.TryGetValue(stickyModel.ConfigId, out ModelAvailability? sa))
				{
					serviceable = !sa.IsDown && sa.AvailableAt <= now;
				}

				if (serviceable)
				{
					return stickyModel;
				}
			}
		}

		// Fall through to the role's ordered list: the first model that can serve RIGHT NOW. One
		// still in a temporary backoff is remembered but passed over, so a fresh selection does not
		// park behind another session's rate limit while a lower-ranked model sits idle. Only when
		// every live model is backing off is the one that recovers SOONEST returned — the caller
		// then waits out the shortest backoff instead of the selection failing outright.
		LlmModel?      backingOff   = null;
		DateTimeOffset backingOffAt = DateTimeOffset.MaxValue;
		foreach (string modelId in role.Models)
		{
			if (!_models.TryGetValue(modelId, out LlmModel? model) || !ServesRole(model, role))
			{
				continue;
			}

			if (model.Config.ContextWindow <= minContextRequired)
			{
				continue;
			}

			if (_availability.TryGetValue(modelId, out ModelAvailability? ma))
			{
				if (ma.IsDown)
				{
					continue;
				}

				if (ma.AvailableAt > now)
				{
					if (ma.AvailableAt < backingOffAt)
					{
						backingOff   = model;
						backingOffAt = ma.AvailableAt;
					}
					continue;
				}
			}
			return model;
		}

		return backingOff;
	}

	private ModelAvailability GetOrCreateAvailability(string configId)
	{
		return _availability.GetOrAdd(configId, _ => new ModelAvailability());
	}

	private EndpointFacts GetOrCreateEndpointFacts(string endpoint)
	{
		return _endpointFacts.GetOrAdd(endpoint, _ => new EndpointFacts());
	}

	// The role preference has three asymmetric writers so an explicit choice can never be
	// clobbered by a turn that was already in flight when the user made it:
	//   /model            → SetRolePreferredModel: unconditional overwrite (user intent wins).
	//   successful turn   → RecordWorkingModel: fills the slot only when EMPTY.
	//   failed model      → ClearRolePreferredModel: empties the slot only when it still names
	//                       the model that failed; selection then reverts to the ranked pecking
	//                       order by availability until the next working model claims the slot.
	public void SetRolePreferredModel(string roleName, string modelId)
	{
		_rolePreferredModel[roleName] = modelId;
	}

	public void RecordWorkingModel(string roleName, string modelId)
	{
		_rolePreferredModel.TryAdd(roleName, modelId);
	}

	public void ClearRolePreferredModel(string roleName, string failedModelId)
	{
		if (_rolePreferredModel.TryGetValue(roleName, out string? current)
			&& string.Equals(current, failedModelId, StringComparison.OrdinalIgnoreCase))
		{
			_rolePreferredModel.TryRemove(new KeyValuePair<string, string>(roleName, current));
		}
	}

	// Reload rollback support: models are published by reference, so the orchestrator snapshots
	// before a /reload and restores if a later stage of the reload fails — keeping "the previous
	// config was kept" true across the whole reload, not per component.
	public Dictionary<string, LlmModel> SnapshotModels()
	{
		return _models;
	}

	public void RestoreModels(Dictionary<string, LlmModel> models)
	{
		_models = models;
	}
}