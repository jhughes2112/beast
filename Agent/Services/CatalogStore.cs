using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

// The last catalog each auto endpoint returned, kept in ~/.beast/catalogs.json across runs, so a start whose fetch is slow (a
// subscription's CLI that stalls) serves the saved catalog instead of waiting. A cache only: settings never read it, and a
// missing or broken file is an empty store. Several agents share the file, so a save merges its endpoints into what is there.
public static class CatalogStore
{
	public static string DefaultPath
	{
		get
		{
			return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beast", "catalogs.json");
		}
	}

	public static Dictionary<string, List<DiscoveredModel>> Load(string path)
	{
		Dictionary<string, List<DiscoveredModel>> catalogs = new Dictionary<string, List<DiscoveredModel>>(StringComparer.OrdinalIgnoreCase);
		try
		{
			if (File.Exists(path))
			{
				Dictionary<string, List<DiscoveredModel>>? read = JsonSerializer.Deserialize(File.ReadAllText(path), BeastJson.Persist.DictionaryStringListDiscoveredModel);
				foreach ((string baseUrl, List<DiscoveredModel> models) in read ?? new Dictionary<string, List<DiscoveredModel>>())
				{
					catalogs[baseUrl] = models;
				}
			}
		}
		catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
		{
			Console.Error.WriteLine($"[CatalogStore] {path} could not be read ({ex.Message}); starting without saved catalogs.");
		}

		return catalogs;
	}

	// Writes these endpoints' catalogs over the file's, keeping the file's other endpoints. A temporary file and a rename, so a
	// reader never sees half a file.
	public static void Save(string path, Dictionary<string, List<DiscoveredModel>> changed)
	{
		try
		{
			Dictionary<string, List<DiscoveredModel>> all = Load(path);
			foreach ((string baseUrl, List<DiscoveredModel> models) in changed)
			{
				all[baseUrl] = models;
			}

			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			string temporary = $"{path}.{Environment.ProcessId}.tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(all, BeastJson.Persist.DictionaryStringListDiscoveredModel));
			File.Move(temporary, path, true);
		}
		catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
		{
			Console.Error.WriteLine($"[CatalogStore] {path} could not be written ({ex.Message}); the catalogs stay in memory for this run.");
		}
	}
}