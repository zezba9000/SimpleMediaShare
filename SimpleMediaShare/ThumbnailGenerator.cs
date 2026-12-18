using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleMediaShare;

sealed class ThumbnailGenerator(string token, HttpClient client = null)
{
	private const int Width = 195, Height = 109;
	private static readonly HttpClient DefaultClient = new()
	{
		Timeout = TimeSpan.FromSeconds(12),
		MaxResponseContentBufferSize = 8 * 1024 * 1024
	};
	private readonly HttpClient http = client ?? DefaultClient;
	private record Metadata(string Title, string Show, string Date, double Duration);
	private record ArtworkQuery(string Title, string Year, string Kind);
	public bool TmdbEnabled => !string.IsNullOrWhiteSpace(token);
	public string TmdbWarning { get; private set; }

	public async Task<bool> GenerateAsync(ScanItem item, bool overwrite = false)
	{
		bool searchTmdb = TmdbEnabled && (item.Kind != ShareKind.Shows || item.IsFolder);
		Metadata metadata = null;
		try
		{
			if (!item.IsFolder) metadata = await ProbeAsync(item.Path);
		}
		catch (Exception e) when (searchTmdb)
		{
			// A filename match can still work without readable container tags.
			Console.WriteLine($"FFprobe: {e.Message}");
		}

		byte[] jpeg = searchTmdb ? await FindArtworkAsync(item, metadata) : null;
		bool fromTmdb = IsJpeg(jpeg);
		if (!fromTmdb && item.IsFolder)
		{
			if (item.Fallback == null) throw new InvalidDataException("No cover available for this folder.");
			jpeg = await EncodeImageAsync(item.Fallback);
		}
		else if (!fromTmdb)
		{
			if (metadata == null || !double.IsFinite(metadata.Duration) || metadata.Duration <= 0)
				throw new InvalidDataException("FFprobe could not determine the video duration.");
			string midpoint = (metadata.Duration / 2).ToString("0.######", CultureInfo.InvariantCulture);
			jpeg = await EncodeAsync(["-ss", midpoint, "-i", item.Path, "-map", "0:V:0"]);
		}
		await PublishAsync(item.Image, jpeg, overwrite);
		return fromTmdb;
	}

	public static async Task SaveUploadAsync(string path, byte[] data, bool overwrite)
	{
		if (!(data is [0xff, 0xd8, 0xff, ..] or [0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10, ..])
			&& !(data.AsSpan().StartsWith("RIFF"u8) && data.Length >= 12 && data.AsSpan(8, 4).SequenceEqual("WEBP"u8)))
			throw new InvalidDataException("Choose a JPEG, PNG or WebP image.");
		await PublishAsync(path, await EncodeImageAsync("pipe:0", data), overwrite);
	}

	public static async Task<bool> ResizeAsync(string path)
	{
		byte[] output = await RunAsync("ffprobe", "-v", "error", "-protocol_whitelist", "file",
			"-f", "image2pipe", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height", "-of", "json", path);
		using var doc = JsonDocument.Parse(output);
		var streams = doc.RootElement.GetProperty("streams");
		if (streams.GetArrayLength() == 0) throw new InvalidDataException("Unreadable thumbnail.");
		var image = streams[0];
		if (Text(image, "codec_name") == "mjpeg" && image.GetProperty("width").GetInt32() == Width
			&& image.GetProperty("height").GetInt32() == Height) return false;
		await PublishAsync(path, await EncodeImageAsync(path), true);
		return true;
	}

	private static Task<byte[]> EncodeImageAsync(string path, byte[] data = null) =>
		EncodeAsync(["-xerror", "-max_pixels", "67108864", "-f", "image2pipe", "-i", path], data);

	private static async Task<byte[]> EncodeAsync(string[] input, byte[] data = null)
	{
		byte[] jpeg = await RunAsync(data, "ffmpeg", ["-nostdin", "-v", "error",
			"-protocol_whitelist", data == null ? "file" : "pipe", ..input,
			"-frames:v", "1", "-vf", $"scale={Width}:{Height},setsar=1", "-map_metadata", "-1",
			"-pix_fmt", "yuvj444p", "-c:v", "mjpeg", "-q:v", "4", "-f", "image2pipe", "pipe:1"]);
		if (!IsJpeg(jpeg)) throw new InvalidDataException("FFmpeg returned no thumbnail.");
		return jpeg;
	}

	private static async Task PublishAsync(string path, byte[] jpeg, bool overwrite)
	{
		// Keep the previous image in place until the new JPEG is ready.
		string temp = Path.Combine(Path.GetDirectoryName(path), $".{Guid.NewGuid():N}.tmp");
		try
		{
			await File.WriteAllBytesAsync(temp, jpeg);
			File.Move(temp, path, overwrite);
		}
		finally
		{
			File.Delete(temp);
		}
	}

	private static bool IsJpeg(byte[] data) => data is [0xff, 0xd8, 0xff, .., 0xff, 0xd9];

	private static async Task<Metadata> ProbeAsync(string video)
	{
		byte[] output = await RunAsync("ffprobe", "-v", "error", "-protocol_whitelist", "file",
			"-show_entries", "format=duration:format_tags=title,show,date,year", "-of", "json", video);
		using var doc = JsonDocument.Parse(output);
		var format = doc.RootElement.GetProperty("format");
		double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double duration);
		string title = null, show = null, date = null;
		if (format.TryGetProperty("tags", out var tags))
		{
			foreach (var tag in tags.EnumerateObject())
			{
				switch (tag.Name.ToLowerInvariant())
				{
					case "title": title = tag.Value.GetString(); break;
					case "show": show = tag.Value.GetString(); break;
					case "year": case "date": date = tag.Value.GetString(); break;
				}
			}
		}
		return new(title, show, date, duration);
	}

	private static string Text(JsonElement element, string key) =>
		element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private static ArtworkQuery ParseQuery(string raw, string kind, string fallbackYear = "")
	{
		if (string.IsNullOrWhiteSpace(raw)) return null;
		string title = Regex.Replace(raw, @"[._]+", " ").Trim();
		var episode = Regex.Match(title, @"(?i)(?<![a-z0-9])S\d{1,2}E\d{1,3}(?!\d)");
		if (episode.Success)
		{
			title = title[..episode.Index];
			if (kind == "movie") kind = "tv";
		}
		var year = Regex.Match(title, @"(?<=\D)(19|20)\d{2}(?!\d)");
		if (year.Success) title = title[..year.Index];
		title = Regex.Split(title, @"(?i)\b(?:480p|720p|1080p|2160p|BluRay|WEB-DL|x26[45])\b")[0]
			.Trim(' ', '-', '(', '[');
		if (Normalize(title).Length == 0) return null;
		string date = year.Success ? year.Value : fallbackYear;
		return new(title, kind == "tv" ? "" : date, kind);
	}

	private async Task<byte[]> FindArtworkAsync(ScanItem item, Metadata metadata)
	{
		if (item.IsFolder)
		{
			string kind = item.Kind switch
			{
				ShareKind.Shows => "tv",
				ShareKind.Movies => "movie",
				_ => "multi"
			};
			return await TryArtworkAsync(ParseQuery(Path.GetFileName(item.Path), kind));
		}

		// The filename search must not inherit a bad title or year from the container.
		var filename = ParseQuery(Path.GetFileNameWithoutExtension(item.Path), "movie");
		string year = Regex.Match(metadata?.Date ?? "", @"^(19|20)\d{2}").Value;
		if (year == "") year = filename?.Year ?? "";
		var tagged = string.IsNullOrWhiteSpace(metadata?.Show)
			? ParseQuery(metadata?.Title, "movie", year)
			: ParseQuery(metadata.Show, "tv");

		// A plain episode title is not a series name. Ignore generic encoder tags too.
		if (tagged == null || tagged == filename || (filename?.Kind == "tv" && tagged.Kind == "movie")
			|| Regex.IsMatch(Normalize(tagged.Title), @"^(unknown|untitled|title|track|video|movie)\d*$"))
			return await TryArtworkAsync(filename);

		return await TryArtworkAsync(tagged) ?? await TryArtworkAsync(filename);
	}

	private async Task<byte[]> TryArtworkAsync(ArtworkQuery query)
	{
		if (query == null) return null;
		try
		{
			byte[] jpeg = await SearchAsync(query.Title, query.Year, query.Kind);
			return IsJpeg(jpeg) ? await EncodeImageAsync("pipe:0", jpeg) : null;
		}
		catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException
			or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidDataException)
		{
			Console.WriteLine($"TMDB: {e.Message}");
			TmdbWarning = e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized }
				? "TMDB rejected the read token. Check TMDB_READ_TOKEN. Local images were used where possible."
				: "Some TMDB requests failed. Local images were used where possible.";
			return null;
		}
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
			string size = backdrop == null ? "w342" : "w300";
			return await http.GetByteArrayAsync($"https://image.tmdb.org/t/p/{size}{path}");
		}
		return null;
	}

	private static string Normalize(string title) => Regex.Replace(title ?? "", @"[^\p{L}\p{N}]", "").ToLowerInvariant();

	private static Task<byte[]> RunAsync(string tool, params string[] arguments) => RunAsync(null, tool, arguments);

	private static async Task<byte[]> RunAsync(byte[] input, string tool, params string[] arguments)
	{
		string local = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? tool + ".exe" : tool);
		var start = new ProcessStartInfo(File.Exists(local) ? local : tool)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
			RedirectStandardInput = input != null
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
			throw new IOException($"Cannot start {tool}. Install FFmpeg and FFprobe on PATH or beside SimpleMediaShare.", e);
		}
		using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
		using var output = new MemoryStream();
		try
		{
			var errors = process.StandardError.ReadToEndAsync(timeout.Token);
			var read = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
			if (input != null)
			{
				using var stdin = process.StandardInput.BaseStream;
				await stdin.WriteAsync(input, timeout.Token);
			}
			await read;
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
