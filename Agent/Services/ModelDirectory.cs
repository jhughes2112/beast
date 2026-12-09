using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;

// One model an endpoint offers, on or off, for list_models and model_details. How it is paid for decides whether the assistant
// may use it freely: a local model and a free one cost nothing, a plan uses a subscription's limits, the rest cost money per token.
public sealed class ModelEntry
{
	public readonly string       Id;
	public readonly string       Name;
	public readonly string       Summary;
	public readonly string       BaseUrl;
	public readonly string       Endpoint;
	public readonly bool         Enabled;
	public readonly bool         Plan;
	public readonly bool         Local;
	public readonly bool         Manual;
	public readonly decimal      CostIn;
	public readonly decimal      CostOut;
	public readonly decimal      CostCache;
	public readonly int          Context;
	public readonly int          MaxOutput;
	public readonly List<string> Inputs;
	public readonly List<string> Outputs;
	public readonly List<string> Efforts;

	// Costs are per million tokens in US dollars, -1 when unknown; context and maxOutput are 0 when unknown.
	public ModelEntry(string baseUrl, string id, string name, string summary, bool enabled, bool manual, (decimal input, decimal output, decimal cached) cost,
		int context, int maxOutput, List<string> inputs, List<string> outputs, List<string> efforts)
	{
		Id        = id;
		Name      = name;
		Summary   = summary;
		BaseUrl   = baseUrl;
		Endpoint  = ModelDirectory.Host(baseUrl);
		Enabled   = enabled;
		Plan      = ClaudeCode.IsEndpoint(baseUrl) || ChatGptSubscription.IsEndpoint(baseUrl) || Antigravity.IsEndpoint(baseUrl);
		Local     = !Plan && ModelDirectory.IsLocal(baseUrl);
		Manual    = manual;
		CostIn    = cost.input;
		CostOut   = cost.output;
		CostCache = cost.cached;
		Context   = context;
		MaxOutput = maxOutput;
		Inputs    = inputs;
		Outputs   = outputs;
		Efforts   = efforts;
	}

	// What using the model costs, in words.
	public string Price
	{
		get
		{
			string price;
			if (Plan)
			{
				price = "subscription plan: no charge per token, uses the plan's limits";
			}
			else if (CostIn == 0m && CostOut == 0m)
			{
				price = Local ? "local, free" : "free";
			}
			else if (CostIn < 0m && CostOut < 0m)
			{
				price = Local ? "local, free" : "price unknown";
			}
			else
			{
				price = $"${Money(CostIn)} in, ${Money(CostOut)} out per million tokens";
			}

			return price;
		}
	}

	public static string Money(decimal amount)
	{
		return amount < 0m ? "?" : amount.ToString("0.00##", CultureInfo.InvariantCulture);
	}
}

// Every model the user's endpoints offer: an auto endpoint's last fetched catalog with its settings entries, and a hand-written
// provider's models.
public static class ModelDirectory
{
	public static List<ModelEntry> Entries(BeastSettings settings, LlmRegistry registry)
	{
		List<ModelEntry> entries = new List<ModelEntry>();
		foreach (AutoProviderConfig provider in settings.Auto)
		{
			List<DiscoveredModel> catalog = registry.CachedCatalog(provider.BaseUrl) ?? new List<DiscoveredModel>();
			foreach (DiscoveredModel found in catalog)
			{
				bool enabled = false;
				foreach (AutoModelConfig model in provider.Models)
				{
					enabled = enabled || (model.Enabled && string.Equals(model.Id, found.Id, StringComparison.OrdinalIgnoreCase));
				}

				entries.Add(new ModelEntry(provider.BaseUrl, found.Id, found.Name.Length > 0 ? found.Name : found.Id, found.Summary, enabled, false,
					(found.CostInput, found.CostOutput, found.CostCacheRead), found.ContextWindow, found.MaxOutputTokens,
					found.Modalities != null ? new List<string>(found.Modalities) : new List<string> { "text" },
					found.Outputs != null ? new List<string>(found.Outputs) : new List<string>       { "text" },
					found.Efforts != null ? new List<string>(found.Efforts) : new List<string>()));
			}

			// A configured model the catalog does not list (yet) still shows, with what the settings know.
			foreach (AutoModelConfig model in provider.Models)
			{
				bool listed = false;
				foreach (DiscoveredModel found in catalog)
				{
					listed = listed || string.Equals(model.Id, found.Id, StringComparison.OrdinalIgnoreCase);
				}

				if (!listed)
				{
					entries.Add(new ModelEntry(provider.BaseUrl, model.Id, model.Id, string.Empty, model.Enabled, false, (-1m, -1m, -1m), model.ContextWindow, model.MaxOutputTokens,
						new List<string> { "text" }, new List<string> { "text" }, new List<string>()));
				}
			}
		}

		foreach (ProviderConfig provider in settings.Providers)
		{
			foreach (ModelConfig model in provider.Models)
			{
				entries.Add(new ModelEntry(provider.BaseUrl, model.Id, model.Name.Length > 0 ? model.Name : model.Id, string.Empty, model.Enabled, true,
					(model.Cost.Input, model.Cost.Output, model.Cost.CacheRead), model.ContextWindow, model.MaxOutputTokens,
					new List<string>(model.Input), model.Output.Count > 0 ? new List<string>(model.Output) : new List<string> { "text" }, new List<string>()));
			}
		}

		return entries;
	}

	// "peachy.local:8000" from "http://peachy.local:8000/v1"; a scheme-only address reads as its scheme.
	public static string Host(string baseUrl)
	{
		string host = baseUrl;
		if (Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri))
		{
			bool web = uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
			host     = web && uri.Host.Length > 0 ? (uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}") : uri.Scheme;
		}

		return host;
	}

	// This computer or the local network: localhost, the container's way to the host, a .local name, or a private address.
	public static bool IsLocal(string baseUrl)
	{
		bool local = false;
		if (Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri))
		{
			string host = uri.Host.ToLowerInvariant();
			local       = host == "localhost" || host == "host.docker.internal" || host.EndsWith(".local", StringComparison.Ordinal);
			if (!local && IPAddress.TryParse(host, out IPAddress? address))
			{
				byte[] b = address.GetAddressBytes();
				local    = IPAddress.IsLoopback(address) || (b.Length == 4 && (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)));
			}
		}

		return local;
	}

	// One line per model whose id, name, endpoint or summary holds the filter (any case), the ones that are on first.
	public static string List(List<ModelEntry> entries, string filter)
	{
		StringBuilder text  = new StringBuilder();
		int           shown = 0;
		foreach (bool on in new bool[] { true, false })
		{
			foreach (ModelEntry entry in entries)
			{
				bool matches = filter.Length == 0 || entry.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) || entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
					|| entry.Endpoint.Contains(filter, StringComparison.OrdinalIgnoreCase) || entry.Summary.Contains(filter, StringComparison.OrdinalIgnoreCase);
				if (entry.Enabled == on && matches)
				{
					string summary = entry.Summary.Length > 0 ? $" | {entry.Summary}" : "";
					string context = entry.Context > 0 ? $"{entry.Context / 1000}K context" : "context unknown";
					text.Append($"{entry.Id} | {entry.Name} | {entry.Endpoint} | {(on ? "on" : "off")} | {entry.Price} | {context} | {string.Join(", ", entry.Inputs)} -> {string.Join(", ", entry.Outputs)}{summary}\n");
					shown++;
				}
			}
		}

		string header = $"{shown} models (id | name | endpoint | on or off | price | context | inputs -> outputs | summary). The models that are on serve the roles now; one that is off needs request_model first.\n";
		string none   = filter.Length > 0 ? $"No model matches \"{filter}\"." : "No models are known: no endpoint is set up, or none could be reached yet.";
		return shown > 0 ? $"{header}{text.ToString().TrimEnd()}" : none;
	}

	// The entry for an id, or for "endpoint/id" when two endpoints offer the same id; null with the reason when none or ambiguous.
	public static (ModelEntry? Entry, string Error) Find(List<ModelEntry> entries, string model)
	{
		List<ModelEntry> found = new List<ModelEntry>();
		foreach (ModelEntry entry in entries)
		{
			if (string.Equals(entry.Id, model, StringComparison.OrdinalIgnoreCase) || string.Equals($"{entry.Endpoint}/{entry.Id}", model, StringComparison.OrdinalIgnoreCase))
			{
				found.Add(entry);
			}
		}

		(ModelEntry? Entry, string Error) result = (null, $"Error: no model \"{model}\". Call list_models for the ids.");
		if (found.Count == 1)
		{
			result = (found[0], string.Empty);
		}
		else if (found.Count > 1)
		{
			List<string> names = new List<string>();
			foreach (ModelEntry entry in found)
			{
				names.Add($"{entry.Endpoint}/{entry.Id}");
			}

			result = (null, $"Error: \"{model}\" is offered by more than one endpoint. Name it as one of: {string.Join(", ", names)}.");
		}

		return result;
	}

	// Everything known about one model, and the roles that list it.
	public static string Details(ModelEntry entry, List<string> roles)
	{
		StringBuilder text = new StringBuilder();
		text.Append($"id: {entry.Id}\nname: {entry.Name}\nendpoint: {entry.Endpoint}\nstate: {(entry.Enabled ? "on" : "off")}\nprice: {entry.Price}\n");
		if (entry.CostCache >= 0m && !entry.Plan)
		{
			text.Append($"cached input: ${ModelEntry.Money(entry.CostCache)} per million tokens\n");
		}

		text.Append($"context: {(entry.Context > 0 ? $"{entry.Context} tokens" : "unknown")}\n");
		text.Append($"longest reply: {(entry.MaxOutput > 0 ? $"{entry.MaxOutput} tokens" : "unknown")}\n");
		text.Append($"inputs: {string.Join(", ", entry.Inputs)}\noutputs: {string.Join(", ", entry.Outputs)}\n");
		text.Append($"reasoning efforts: {(entry.Efforts.Count > 0 ? string.Join(", ", entry.Efforts) : "none")}\n");
		text.Append($"summary: {(entry.Summary.Length > 0 ? entry.Summary : "none")}\n");
		text.Append($"roles that list it: {(roles.Count > 0 ? string.Join(", ", roles) : "none")}");
		if (entry.Manual)
		{
			text.Append("\nIt is in a hand-written provider: only the user can turn it on or off, in settings.json.");
		}

		return text.ToString();
	}
}