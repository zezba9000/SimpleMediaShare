using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VLCVideoShare;

sealed class ThumbnailGenerator(string token, HttpClient client = null)
{
	private static readonly HttpClient DefaultClient = new()
	{
		Timeout = TimeSpan.FromSeconds(12),
		MaxResponseContentBufferSize = 8 * 1024 * 1024
	};
	private readonly HttpClient http = client ?? DefaultClient;
	private record Metadata(string Title, string Date, double Duration);
	public bool TmdbEnabled => !string.IsNullOrWhiteSpace(token);
	public string TmdbWarning { get; private set; }

	public async Task<bool> GenerateAsync(ScanItem item)
	{
		Metadata metadata = null;
		try
		{
			if (!item.IsFolder) metadata = await ProbeAsync(item.Path);
		}
		catch (Exception e) when (TmdbEnabled)
		{
			// A filename match can still work without readable container tags.
			Console.WriteLine($"FFprobe: {e.Message}");
		}

		byte[] jpeg = null;
		if (TmdbEnabled)
		{
			try
			{
				jpeg = await FindArtworkAsync(item, metadata);
			}
			catch (Exception e)
			{
				Console.WriteLine($"TMDB: {e.Message}");
				TmdbWarning = e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized }
					? "TMDB rejected the read token. Check TMDB_READ_TOKEN. Local images were used where possible."
					: "Some TMDB requests failed. Local images were used where possible.";
			}
		}
		bool fromTmdb = IsJpeg(jpeg);
		if (!fromTmdb && item.IsFolder && item.Fallback == null)
			throw new InvalidDataException("No cover available for this folder.");
		if (!fromTmdb && !item.IsFolder)
		{
			if (metadata == null || !double.IsFinite(metadata.Duration) || metadata.Duration <= 0)
				throw new InvalidDataException("FFprobe could not determine the video duration.");
			string midpoint = (metadata.Duration / 2).ToString("0.######", CultureInfo.InvariantCulture);
			jpeg = await RunAsync("ffmpeg", "-nostdin", "-v", "error", "-protocol_whitelist", "file",
				"-ss", midpoint, "-i", item.Path, "-map", "0:V:0", "-frames:v", "1", "-vf", "scale=640:-2",
				"-c:v", "mjpeg", "-q:v", "3", "-f", "image2pipe", "pipe:1");
			if (!IsJpeg(jpeg)) throw new InvalidDataException("FFmpeg returned no midpoint frame.");
		}

		// Publish a complete JPEG, never replacing a sidecar added during the scan.
		string temp = Path.Combine(Path.GetDirectoryName(item.Image), $".{Guid.NewGuid():N}.tmp");
		try
		{
			if (!fromTmdb && item.IsFolder) File.Copy(item.Fallback, temp);
			else await File.WriteAllBytesAsync(temp, jpeg);
			File.Move(temp, item.Image, overwrite: false);
		}
		finally
		{
			File.Delete(temp);
		}
		return fromTmdb;
	}

	private static bool IsJpeg(byte[] data) => data is [0xff, 0xd8, 0xff, .., 0xff, 0xd9];

	private static async Task<Metadata> ProbeAsync(string video)
	{
		byte[] output = await RunAsync("ffprobe", "-v", "error", "-protocol_whitelist", "file",
			"-show_entries", "format=duration:format_tags=title,date,year", "-of", "json", video);
		using var doc = JsonDocument.Parse(output);
		var format = doc.RootElement.GetProperty("format");
		double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double duration);
		string title = null, date = null;
		if (format.TryGetProperty("tags", out var tags))
		{
			foreach (var tag in tags.EnumerateObject())
			{
				switch (tag.Name.ToLowerInvariant())
				{
					case "title": title = tag.Value.GetString(); break;
					case "year": case "date": date = tag.Value.GetString(); break;
				}
			}
		}
		return new(title, date, duration);
	}

	private static string Text(JsonElement element, string key) =>
		element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private async Task<byte[]> FindArtworkAsync(ScanItem item, Metadata metadata)
	{
		string filename = item.IsFolder ? Path.GetFileName(item.Path) : Path.GetFileNameWithoutExtension(item.Path);
		const string episodePattern = @"(?i)(?<![a-z0-9])S\d{1,2}E\d{1,3}(?!\d)";
		const string yearPattern = @"(?<=\D)(19|20)\d{2}(?!\d)";
		// An episode's title tag is often just the episode name, not the series.
		string[] titles = Regex.IsMatch(filename, episodePattern) ? [filename] : [metadata?.Title, filename];
		string taggedYear = Regex.Match(metadata?.Date ?? "", @"^(19|20)\d{2}").Value;
		if (taggedYear == "") taggedYear = Regex.Match(filename, yearPattern).Value;
		var searched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string raw in titles)
		{
			if (string.IsNullOrWhiteSpace(raw)) continue;
			string title = Regex.Replace(raw, @"[._]+", " ").Trim();
			var episode = Regex.Match(title, episodePattern);
			if (episode.Success) title = title[..episode.Index];
			var year = Regex.Match(title, yearPattern);
			string date = year.Success ? year.Value : taggedYear;
			if (year.Success) title = title[..year.Index];
			title = Regex.Split(title, @"(?i)\b(?:480p|720p|1080p|2160p|BluRay|WEB-DL|x26[45])\b")[0]
				.Trim(' ', '-', '(', '[');
			if (title.Length == 0 || !searched.Add($"{title}/{date}/{episode.Success}")) continue;

			string kind = item.IsFolder ? "multi" : episode.Success ? "tv" : "movie";
			byte[] jpeg = await SearchAsync(title, date, kind);
			if (IsJpeg(jpeg)) return jpeg;
		}
		return null;
	}

	private async Task<byte[]> SearchAsync(string title, string date, string kind)
	{
		string url = $"https://api.themoviedb.org/3/search/{kind}?query={Uri.EscapeDataString(title)}&include_adult=false";
		if (date != "" && kind == "movie") url += $"&primary_release_year={date}";
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
		using var response = await http.SendAsync(request);
		response.EnsureSuccessStatusCode();
		using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
		foreach (var result in doc.RootElement.GetProperty("results").EnumerateArray())
		{
			string type = kind == "multi" ? Text(result, "media_type") : kind;
			if (type is not ("tv" or "movie")) continue;
			string key = type == "tv" ? "name" : "title";
			if (Normalize(title) != Normalize(Text(result, key))
				&& Normalize(title) != Normalize(Text(result, "original_" + key))) continue;
			string release = Text(result, type == "tv" ? "first_air_date" : "release_date");
			if (kind != "tv" && date != "" && release?.StartsWith(date) != true) continue;
			string backdrop = Text(result, "backdrop_path");
			string path = backdrop ?? Text(result, "poster_path");
			if (path == null || !Regex.IsMatch(path, @"^/[\w-]+\.jpg$")) continue;
			string size = backdrop == null ? "w500" : "w780";
			return await http.GetByteArrayAsync($"https://image.tmdb.org/t/p/{size}{path}");
		}
		return null;
	}

	private static string Normalize(string title) => Regex.Replace(title ?? "", @"[^\p{L}\p{N}]", "").ToLowerInvariant();

	private static async Task<byte[]> RunAsync(string tool, params string[] arguments)
	{
		string local = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? tool + ".exe" : tool);
		var start = new ProcessStartInfo(File.Exists(local) ? local : tool)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
		};
		foreach (string argument in arguments) start.ArgumentList.Add(argument);
		start.Environment.Remove("TMDB_READ_TOKEN");
		using var process = new Process { StartInfo = start };
		try
		{
			process.Start();
		}
		catch (System.ComponentModel.Win32Exception e)
		{
			throw new IOException($"Cannot start {tool}. Install FFmpeg and FFprobe on PATH or beside VLCVideoShare.", e);
		}
		using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
		using var output = new MemoryStream();
		try
		{
			var errors = process.StandardError.ReadToEndAsync(timeout.Token);
			await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
			await process.WaitForExitAsync(timeout.Token);
			string error = await errors;
			if (process.ExitCode != 0)
				throw new InvalidDataException($"{tool} failed: {error.Trim()}");
			return output.ToArray();
		}
		catch (OperationCanceledException)
		{
			if (!process.HasExited) process.Kill(entireProcessTree: true);
			throw new TimeoutException($"{tool} timed out.");
		}
	}
}
