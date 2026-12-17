using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SimpleMediaShare;

record ScanStatus(bool TmdbEnabled, bool Running = false, int Existing = 0, int Artwork = 0, int Folders = 0,
	int Frames = 0, int Errors = 0, string Current = null, string LastError = null, bool Finished = false,
	string Warning = null, bool Deleting = false, int Deleted = 0);

sealed class AdminPage(string password, MediaLibrary library)
{
	private const string CookieName = "simplemediashare-admin";
	private readonly object gate = new();
	private string session;
	private DateTime expires;
	private readonly string token = Environment.GetEnvironmentVariable("TMDB_READ_TOKEN");
	private volatile ScanStatus status;
	private Task worker = Task.CompletedTask;

	public async Task HandleAsync(HttpListenerContext context)
	{
		var request = context.Request;
		var response = context.Response;
		response.Headers["Cache-Control"] = "no-store";
		response.Headers["X-Frame-Options"] = "DENY";
		string route = request.Url.AbsolutePath;
		bool post = request.HttpMethod == "POST";
		if (post && request.Headers["X-SimpleMediaShare-Admin"] != "1")
		{
			response.StatusCode = 403;
			return;
		}

		if (post && route == "/admin/login")
		{
			if (request.ContentLength64 is < 1 or > 4096)
			{
				response.StatusCode = 400;
				return;
			}
			var supplied = new byte[request.ContentLength64];
			await request.InputStream.ReadExactlyAsync(supplied);
			if (!CryptographicOperations.FixedTimeEquals(supplied, Encoding.UTF8.GetBytes(password)))
			{
				response.StatusCode = 401;
				return;
			}
			lock (gate)
			{
				session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
				expires = DateTime.UtcNow.AddHours(8);
				response.AddHeader("Set-Cookie", $"{CookieName}={session}; Path=/admin; HttpOnly; SameSite=Strict");
			}
			response.StatusCode = 204;
			return;
		}

		bool authenticated;
		lock (gate)
		{
			authenticated = expires > DateTime.UtcNow && session != null && request.Cookies[CookieName]?.Value == session;
			if (authenticated && post && route == "/admin/logout")
			{
				session = null;
				response.AddHeader("Set-Cookie", $"{CookieName}=; Path=/admin; HttpOnly; SameSite=Strict; Max-Age=0");
				response.StatusCode = 204;
				return;
			}
		}
		if (request.HttpMethod == "GET" && route is "/admin" or "/admin/")
		{
			await WebFiles.AssetAsync(response, authenticated ? "admin.htm" : "login.htm", "text/html; charset=utf-8");
			return;
		}
		if (request.HttpMethod == "GET" && route == "/admin/session")
		{
			await WebFiles.JsonAsync(response, authenticated, WebJson.Default.Boolean);
			return;
		}
		if (!authenticated)
		{
			response.StatusCode = 401;
			return;
		}
		if (post && route is "/admin/thumbnail" or "/admin/thumbnail/delete")
		{
			string path = request.QueryString["path"];
			if (string.IsNullOrWhiteSpace(path))
			{
				response.StatusCode = 400;
				return;
			}
			Task single;
			lock (gate)
			{
				if (!worker.IsCompleted)
				{
					response.StatusCode = 409;
					return;
				}
				worker = single = Task.Run(async () =>
				{
					var item = library.VideoItem(path);
					if (route == "/admin/thumbnail/delete")
					{
						if (!library.DeleteThumbnail(item)) throw new FileNotFoundException();
					}
					else await GenerateAsync(new ThumbnailGenerator(token), item, true);
				});
			}
			await single;
			response.StatusCode = 204;
			return;
		}
		bool deleting = route == "/admin/thumbnails/delete";
		bool folderOnly = route == "/admin/thumbnails/folder";
		bool valid = post ? route == "/admin/thumbnails" || deleting || folderOnly
			: request.HttpMethod == "GET" && route == "/admin/thumbnails";
		if (!valid)
		{
			response.StatusCode = 404;
			return;
		}

		if (post)
		{
			string folder = null;
			if (folderOnly)
			{
				string path = request.QueryString["path"];
				if (string.IsNullOrWhiteSpace(path))
				{
					response.StatusCode = 400;
					return;
				}
				folder = await Task.Run(() => library.Resolve(path));
				if (!Directory.Exists(folder)) throw new DirectoryNotFoundException();
			}
			lock (gate)
			{
				if (!worker.IsCompleted) response.StatusCode = 409;
				else
				{
					var generator = new ThumbnailGenerator(token);
					status = new(generator.TmdbEnabled, Running: true, Deleting: deleting);
					bool includeFolders = request.QueryString["folders"] == "true";
					bool regenerate = folderOnly || request.QueryString["regenerate"] == "true";
					worker = Task.Run(() => ScanAsync(generator, includeFolders, regenerate, folder));
					response.StatusCode = 202;
				}
			}
		}
		await WebFiles.JsonAsync(response, status ?? new(!string.IsNullOrWhiteSpace(token)), WebJson.Default.ScanStatus);
	}

	private Task<bool> GenerateAsync(ThumbnailGenerator generator, ScanItem item, bool regenerate)
	{
		// Existing artwork must pass the same share and link checks as a thumbnail read.
		bool overwrite = regenerate && File.Exists(item.Image);
		if (overwrite) library.Resolve(item.Image);
		return generator.GenerateAsync(item, overwrite);
	}

	private async Task ScanAsync(ThumbnailGenerator generator, bool includeFolders, bool regenerate, string folder)
	{
		void Report(string message)
		{
			Console.WriteLine($"Thumbnail scan: {message}");
			status = status with { Errors = status.Errors + 1, LastError = message };
		}

		try
		{
			// Only one worker touches the drives, even if multiple requests start a scan.
			foreach (var item in library.Scan(includeFolders, Report, folder))
			{
				if (!status.Deleting && !regenerate && File.Exists(item.Image))
				{
					status = status with { Existing = status.Existing + 1 };
					continue;
				}
				status = status with { Current = Path.GetFileName(item.Path), Warning = generator.TmdbWarning };
				try
				{
					if (status.Deleting)
					{
						if (library.DeleteThumbnail(item)) status = status with { Deleted = status.Deleted + 1 };
						continue;
					}
					bool fromTmdb = await GenerateAsync(generator, item, regenerate);
					status = item.IsFolder ? status with { Folders = status.Folders + 1 }
						: fromTmdb ? status with { Artwork = status.Artwork + 1 }
						: status with { Frames = status.Frames + 1 };
				}
				catch (Exception e)
				{
					Report($"{Path.GetFileName(item.Path)}: {e.Message}");
				}
			}
		}
		catch (Exception e)
		{
			Report(e.Message);
		}
		finally
		{
			status = status with { Running = false, Finished = true, Current = null, Warning = generator.TmdbWarning };
		}
	}
}
