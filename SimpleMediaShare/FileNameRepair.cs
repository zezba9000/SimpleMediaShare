using System.Text;

namespace SimpleMediaShare;

record NameRepairStatus(bool Running = false, int Files = 0, int Folders = 0, int Errors = 0,
	string Current = null, string LastRename = null, string LastError = null, bool Finished = false);

sealed partial class MediaLibrary
{
	public void RepairFileNames(Action<NameRepairStatus> report)
	{
		var status = new NameRepairStatus(Running: true);
		var visited = new HashSet<string>(PathComparer);
		// Renaming an ancestor of another configured share would invalidate its root.
		var fixedPaths = new HashSet<string>(PathComparer);
		foreach (var root in roots)
			for (string path = root; path != null; path = Path.GetDirectoryName(path)) fixedPaths.Add(path);

		void Error(string message)
		{
			Console.WriteLine($"Filename repair: {message}");
			report(status = status with { Errors = status.Errors + 1, LastError = message });
		}

		void Visit(string directory)
		{
			if (!visited.Add(directory)) return;
			report(status = status with { Current = directory });
			FileSystemInfo[] entries;
			try
			{
				entries = new DirectoryInfo(directory).GetFileSystemInfos();
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				Error($"{directory}: {e.Message}");
				return;
			}

			var names = new WindowsFileNames(entries.Select(entry => entry.Name));
			foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
			{
				if ((entry.Attributes & Excluded) != 0) continue;
				bool folder = entry is DirectoryInfo;
				string path = Path.Join(directory, entry.Name);
				try
				{
					string replacement = names.Replacement(entry.Name, folder);
					if (replacement != entry.Name)
					{
						if (fixedPaths.Contains(path))
							throw new IOException("Cannot rename a configured share or its parent.");
						string destination = Path.Join(directory, replacement);
						if (OperatingSystem.IsWindows()) WindowsRename.Move(directory, entry.Name, destination);
						else if (folder) Directory.Move(path, destination);
						else File.Move(path, destination, overwrite: false);
						string change = $"{path} → {replacement}";
						Console.WriteLine($"Filename repair: {change}");
						report(status = status with
						{
							Files = status.Files + (folder ? 0 : 1),
							Folders = status.Folders + (folder ? 1 : 0), LastRename = change
						});
						path = destination;
					}
				}
				catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
				{
					Error($"{path}: {e.Message}");
					continue;
				}
				// Repair the parent first: Windows may not be able to open the old name at all.
				if (folder) Visit(path);
			}
		}

		try
		{
			foreach (var root in roots) Visit(root);
		}
		catch (Exception e) { Error(e.Message); }
		finally { report(status with { Running = false, Finished = true, Current = null }); }
	}
}

// Apply Windows rules even on a Linux server, where Path.GetInvalidFileNameChars differs.
sealed class WindowsFileNames
{
	private readonly HashSet<string> occupied;
	private readonly HashSet<string> stems;
	private readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, string> renamedStems = new(StringComparer.Ordinal);

	public WindowsFileNames(IEnumerable<string> names)
	{
		occupied = new(names, StringComparer.OrdinalIgnoreCase);
		stems = new(occupied.Select(Path.GetFileNameWithoutExtension), StringComparer.OrdinalIgnoreCase);
	}

	private static string Clean(string name)
	{
		var result = new StringBuilder();
		foreach (char c in name)
			result.Append(c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c);
		string clean = result.ToString().TrimEnd(' ', '.');
		if (clean.Length == 0) return "_";
		string device = clean.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
		if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
			|| (device.Length == 4 && device[..3] is "COM" or "LPT" && "123456789¹²³".Contains(device[3])))
			return "_" + clean;
		return clean;
	}

	public string Replacement(string name, bool directory)
	{
		string clean = Clean(name);
		if (seen.Add(name) && clean == name) return name;
		string extension = directory ? "" : Path.GetExtension(clean);
		string stem = clean[..^extension.Length];
		// Work on the raw leaf name: Path.GetFileName would interpret 'A:' as a drive on Windows.
		string original = name.TrimEnd(' ', '.');
		int dot = original.LastIndexOf('.');
		if (dot >= 0) original = original[..dot];
		// Give a video and its matching JPG/subtitles the same suffix on collisions.
		bool changedStem = !directory && original != stem;
		if (changedStem && renamedStems.TryGetValue(original, out var chosen)) stem = chosen;
		for (int i = 1; ; i++)
		{
			string suffix = i == 1 ? "" : $" ({i})";
			string candidate = Fit(stem, suffix + extension) + suffix;
			if (changedStem && !renamedStems.ContainsKey(original) && stems.Contains(candidate)) continue;
			if (!occupied.Add(candidate + extension)) continue;
			if (changedStem) renamedStems.TryAdd(original, candidate);
			stems.Add(candidate);
			return candidate + extension;
		}
	}

	private static string Fit(string stem, string ending)
	{
		// Leave room for a collision suffix without splitting a Unicode character.
		int limit = 255 - (OperatingSystem.IsWindows() ? ending.Length : Encoding.UTF8.GetByteCount(ending));
		if (limit < 1) throw new PathTooLongException("The extension leaves no room for a safe filename.");
		while (stem.Length > limit || (!OperatingSystem.IsWindows() && Encoding.UTF8.GetByteCount(stem) > limit))
			stem = stem[..^(char.IsLowSurrogate(stem[^1]) ? 2 : 1)];
		if (ending.Length == 0) stem = stem.TrimEnd(' ', '.');
		return stem.Length == 0 ? "_" : stem;
	}
}
