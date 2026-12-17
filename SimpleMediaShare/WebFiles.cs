using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SimpleMediaShare;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Listing))]
[JsonSerializable(typeof(ScanStatus))]
[JsonSerializable(typeof(NameRepairStatus))]
[JsonSerializable(typeof(bool))]
partial class WebJson : JsonSerializerContext;

static class WebFiles
{
	public static Task ServeAsync(HttpListenerResponse response, string route)
	{
		string name = route == "/" ? "index.htm" : route[1..];
		string type = name switch
		{
			"index.htm" or "play_video.htm" => "text/html; charset=utf-8",
			"library.js" or "admin.js" or "session.js" => "text/javascript; charset=utf-8",
			"style.css" => "text/css; charset=utf-8",
			"icons.svg" => "image/svg+xml",
			"favicon.ico" => "image/x-icon",
			_ => throw new FileNotFoundException()
		};
		return AssetAsync(response, name, type);
	}

	public static Task AssetAsync(HttpListenerResponse response, string name, string type) =>
		SendAsync(response, Path.Combine(AppContext.BaseDirectory, "Http", name), type);

	public static async Task SendAsync(HttpListenerResponse response, string path, string type)
	{
		using var file = File.OpenRead(path);
		response.ContentType = type;
		response.ContentLength64 = file.Length;
		await file.CopyToAsync(response.OutputStream);
	}

	public static Task JsonAsync<T>(HttpListenerResponse response, T value, JsonTypeInfo<T> type)
	{
		response.AddHeader("Cache-Control", "no-store");
		response.ContentType = "application/json; charset=utf-8";
		return JsonSerializer.SerializeAsync(response.OutputStream, value, type);
	}
}
