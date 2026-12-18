using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SimpleMediaShare;

record ScanStatus(bool TmdbEnabled, bool HasShowShares, bool HasMovieShares, bool Running = false,
	int Existing = 0, int Artwork = 0, int Folders = 0,
	int Frames = 0, int Errors = 0, string Current = null, string LastError = null, bool Finished = false,
	string Warning = null, bool Deleting = false, int Deleted = 0, bool Resizing = false, int Resized = 0);

sealed class AdminPage(string password, MediaLibrary library)
{
	private const string CookieName = "simplemediashare-admin";
	private readonly object gate = new();
	private string session;
	private DateTime expires;
	private readonly string token = Environment.GetEnvironmentVariable("TMDB_READ_TOKEN");
	private volatile ScanStatus status;
	private volatile NameRepairStatus repair = new();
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
		if (route == "/admin/filenames" && (post || request.HttpMethod == "GET"))
		{
			if (post)
			{
				if (request.QueryString["confirm"] != "true")
				{
					response.StatusCode = 400;
					return;
				}
				lock (gate)
				{
					if (!worker.IsCompleted) response.StatusCode = 409;
					else
					{
						repair = new(Running: true);
						worker = Task.Run(() => library.RepairFileNames(progress => repair = progress));
						response.StatusCode = 202;
					}
				}
			}
			await WebFiles.JsonAsync(response, repair, WebJson.Default.NameRepairStatus);
			return;
		}
		if (request.HttpMethod == "GET" && route == "/admin/thumbnail/download")
		{
			var image = library.Thumbnail(request.QueryString["path"]);
			response.Headers["Content-Disposition"] = "attachment";
			await WebFiles.SendAsync(response, image, "image/jpeg");
			return;
		}
		if (post && route is "/admin/thumbnail" or "/admin/thumbnail/delete" or "/admin/thumbnail/upload")
		{
			string path = request.QueryString["path"];
			if (string.IsNullOrWhiteSpace(path))
			{
				response.StatusCode = 400;
				return;
			}
			if (route == "/admin/thumbnail/upload" && request.ContentLength64 is < 1 or > 16 * 1024 * 1024)
			{
				response.StatusCode = 413;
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
					var item = library.ThumbnailItem(path);
					if (route == "/admin/thumbnail/upload")
					{
						var data = new byte[request.ContentLength64];
						await request.InputStream.ReadExactlyAsync(data);
						await ThumbnailGenerator.SaveUploadAsync(item.Image, data, CanOverwrite(item));
					}
					else if (route == "/admin/thumbnail/delete")
					{
						if (!library.DeleteThumbnail(item)) throw new FileNotFoundException();
					}
					else if (item.IsFolder) throw new ArgumentException("Expected a video.");
					else await new ThumbnailGenerator(token).GenerateAsync(item, CanOverwrite(item));
				});
			}
			try
			{
				await single;
				response.StatusCode = 204;
			}
			catch (InvalidDataException) when (route == "/admin/thumbnail/upload")
			{
				response.StatusCode = 400;
			}
			return;
		}
		bool deleting = route is "/admin/thumbnails/delete" or "/admin/thumbnails/folder/delete";
		bool folderOnly = route is "/admin/thumbnails/folder" or "/admin/thumbnails/folder/delete";
		bool resizing = route == "/admin/thumbnails/resize";
		bool valid = post ? route == "/admin/thumbnails" || deleting || folderOnly || resizing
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
					status = new(generator.TmdbEnabled, library.HasShowShares, library.HasMovieShares,
						Running: true, Deleting: deleting, Resizing: resizing);
					bool includeFolders = resizing || (folderOnly && deleting) || request.QueryString["folders"] == "true";
					bool regenerate = folderOnly || request.QueryString["regenerate"] == "true";
					worker = Task.Run(() => ScanAsync(generator, includeFolders, regenerate, folder));
					response.StatusCode = 202;
				}
			}
		}
		await WebFiles.JsonAsync(response, status ?? new(!string.IsNullOrWhiteSpace(token), library.HasShowShares,
			library.HasMovieShares), WebJson.Default.ScanStatus);
	}

	private bool CanOverwrite(ScanItem item)
	{
		// Existing artwork must pass the same share and link checks as a thumbnail read.
		if (!File.Exists(item.Image)) return false;
		library.Resolve(item.Image);
		return true;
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
			bool existingOnly = status.Deleting || status.Resizing;
			foreach (var item in library.Scan(includeFolders, Report, folder, existingOnly))
			{
				if (!existingOnly && !regenerate && File.Exists(item.Image))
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
					if (status.Resizing)
					{
						bool changed = await ThumbnailGenerator.ResizeAsync(library.Resolve(item.Image));
						status = changed ? status with { Resized = status.Resized + 1 }
							: status with { Existing = status.Existing + 1 };
						continue;
					}
					bool fromTmdb = await generator.GenerateAsync(item, regenerate && CanOverwrite(item));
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
