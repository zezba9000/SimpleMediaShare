namespace SimpleMediaShare;

record Folder(string Name, string Path, bool HasThumbnail = false);
enum ShareKind { Standard, Shows, Movies }
record ScanItem(string Path, string Image, bool IsFolder = false, string Fallback = null, ShareKind Kind = ShareKind.Standard);
record MediaFile(string Name, string Path, long Size, bool Video, bool HasThumbnail);
record Listing(string ExternalAddress, bool AdminEnabled, bool AllowDownloads, List<Folder> Breadcrumbs,
	List<Folder> Folders, List<MediaFile> Files);

sealed partial class MediaLibrary
{
	private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".mp4", ".mkv", ".avi", ".mov", ".m4v", ".webm", ".wmv", ".flv", ".mpg", ".mpeg",
		".ts", ".m2ts", ".mts", ".vob", ".ogv", ".3gp", ".asf", ".divx", ".mxf", ".m2v"
	};
	private const FileAttributes Excluded = FileAttributes.Hidden | FileAttributes.ReparsePoint;
	private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
		? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	private readonly string[] roots;
	private readonly HashSet<string> showRoots;
	private readonly HashSet<string> movieRoots;
	public bool HasShowShares => showRoots.Count != 0;
	public bool HasMovieShares => movieRoots.Count != 0;

	public MediaLibrary(IEnumerable<string> paths, IEnumerable<string> showPaths = null, IEnumerable<string> moviePaths = null)
	{
		static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
		roots = paths.Select(Normalize).Distinct(PathComparer).ToArray();
		showRoots = (showPaths ?? []).Select(Normalize).ToHashSet(PathComparer);
		movieRoots = (moviePaths ?? []).Select(Normalize).ToHashSet(PathComparer);
	}

	// Always measure cover depth from the closest marked root, even for a scoped scan.
	private (string Root, ShareKind Kind) CollectionFor(string directory)
	{
		if (!HasShowShares && !HasMovieShares) return default;
		for (string current = directory; current != null; current = Path.GetDirectoryName(current))
		{
			if (showRoots.Contains(current)) return (current, ShareKind.Shows);
			if (movieRoots.Contains(current)) return (current, ShareKind.Movies);
		}
		return default;
	}

	private string ShareRoot(string path)
	{
		foreach (var root in roots)
		{
			var relative = Path.GetRelativePath(root, path);
			if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar)
				|| Path.IsPathRooted(relative)) continue;
			return root;
		}
		throw new UnauthorizedAccessException();
	}

	public string Resolve(string path)
	{
		string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
		string root = ShareRoot(full);
		// Do not follow links inside a share to another part of the filesystem.
		for (string current = full; !PathComparer.Equals(current, root); current = Path.GetDirectoryName(current))
		{
			if ((File.GetAttributes(current) & Excluded) != 0) throw new UnauthorizedAccessException();
		}
		return full;
	}

	private static string FolderImage(string path) => Path.Combine(path, "folder.jpg");

	public bool DeleteThumbnail(ScanItem item)
	{
		// A video named "folder.mp4" must not bypass the folder cover opt-in.
		if (!item.IsFolder && PathComparer.Equals(Path.GetFileName(item.Image), "folder.jpg")) return false;
		if (!File.Exists(item.Image)) return false;
		File.Delete(Resolve(item.Image));
		return true;
	}

	public ScanItem ThumbnailItem(string path)
	{
		path = Resolve(path);
		if (Directory.Exists(path)) return new(path, FolderImage(path), true);
		if (!VideoExtensions.Contains(Path.GetExtension(path)) || !File.Exists(path))
			throw new FileNotFoundException();
		return new(path, Path.ChangeExtension(path, ".jpg"), Kind: CollectionFor(Path.GetDirectoryName(path)).Kind);
	}

	public string Thumbnail(string path) => Resolve(ThumbnailItem(path).Image);

	private static Folder Describe(string path) => new(new DirectoryInfo(path).Name, path, File.Exists(FolderImage(path)));

	public Listing List(string path, string address, bool adminEnabled, bool allowDownloads)
	{
		var listing = new Listing(address, adminEnabled, allowDownloads, [], [], []);
		if (path is "$root$" or "$root$/")
		{
			listing.Folders.AddRange(roots.Select(Describe));
			return listing;
		}

		path = Resolve(path);
		string root = ShareRoot(path);
		for (string current = path; ; current = Path.GetDirectoryName(current))
		{
			listing.Breadcrumbs.Insert(0, new(new DirectoryInfo(current).Name, current));
			if (PathComparer.Equals(current, root)) break;
		}

		var directory = new DirectoryInfo(path);
		var entries = directory.EnumerateFileSystemInfos()
			.Where(entry => (entry.Attributes & Excluded) == 0)
			.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
		// Use the directory listing instead of probing the disk once per video.
		var files = entries.OfType<FileInfo>().ToList();
		var names = files.Select(file => file.Name).ToHashSet(PathComparer);
		var covers = files.Where(file => VideoExtensions.Contains(file.Extension))
			.Select(file => Path.ChangeExtension(file.Name, ".jpg")).ToHashSet(PathComparer);
		foreach (var folder in entries.OfType<DirectoryInfo>())
			listing.Folders.Add(Describe(folder.FullName));
		foreach (var file in files)
		{
			if (covers.Contains(file.Name) || PathComparer.Equals(file.Name, "folder.jpg")) continue;
			bool video = VideoExtensions.Contains(file.Extension);
			bool thumbnail = video && names.Contains(Path.ChangeExtension(file.Name, ".jpg"));
			listing.Files.Add(new(file.Name, file.FullName, file.Length, video, thumbnail));
		}
		return listing;
	}

	public IEnumerable<ScanItem> Scan(bool includeFolders, Action<string> onError, string folder = null, bool existingOnly = false)
	{
		var visited = new HashSet<string>(PathComparer);
		return folder == null ? roots.SelectMany(Visit) : Visit(folder);

		static bool UsableCover(string image) => File.Exists(image) && (File.GetAttributes(image) & Excluded) == 0;

		IEnumerable<ScanItem> Visit(string path)
		{
			if (!visited.Add(path)) yield break;
			FileSystemInfo[] entries;
			try
			{
				entries = new DirectoryInfo(path).GetFileSystemInfos();
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException)
			{
				onError(e.Message);
				yield break;
			}

			// Maintenance also covers folder.jpg in folders without videos. Process shared sidecars once.
			var images = existingOnly ? entries.OfType<FileInfo>()
				.Where(file => (file.Attributes & Excluded) == 0 && PathComparer.Equals(file.Extension, ".jpg"))
				.Select(file => file.Name).ToHashSet(PathComparer) : null;

			var (collectionRoot, kind) = CollectionFor(path);
			bool marked = kind != ShareKind.Standard;
			// Only direct children of marked roots get covers. Maintenance still sees all existing covers.
			bool generateCover = includeFolders && !existingOnly &&
				(!marked || PathComparer.Equals(Path.GetDirectoryName(path), collectionRoot));
			bool containsVideos = false;
			string fallback = null;
			foreach (var entry in entries.OrderBy(e => e is DirectoryInfo).ThenBy(e => e.Name))
			{
				if ((entry.Attributes & Excluded) != 0) continue;
				string image;
				if (entry is DirectoryInfo)
				{
					foreach (var child in Visit(entry.FullName))
					{
						containsVideos = true;
						yield return child;
						// Nested folders have no generated cover, so use a video directly if TMDB misses.
						if (generateCover && marked && !child.IsFolder && fallback == null && UsableCover(child.Image))
							fallback = child.Image;
					}
					if (marked) continue;
					image = FolderImage(entry.FullName);
				}
				else if (VideoExtensions.Contains(entry.Extension))
				{
					containsVideos = true;
					image = Path.ChangeExtension(entry.FullName, ".jpg");
					string name = Path.GetFileName(image);
					if ((!generateCover || marked) && PathComparer.Equals(name, "folder.jpg")) continue;
					if (existingOnly && !images.Remove(name)) continue;
					yield return new(entry.FullName, image, Kind: kind);
				}
				else continue;

				if (generateCover && fallback == null && UsableCover(image)) fallback = image;
			}
			if (existingOnly ? includeFolders && images.Contains("folder.jpg") : generateCover && containsVideos)
				yield return new(path, FolderImage(path), true, fallback, kind);
		}
	}
}
