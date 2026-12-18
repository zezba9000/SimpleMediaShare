#define ALLOW_DEBUG_PATH
#define USE_STREAM_THREADS

using Reign;
using System.Net;
using System.Text.RegularExpressions;

namespace SimpleMediaShare
{
    static class Program
    {
        private static Thread httpThread;
		private static bool httpThreadAlive;

		private static HttpListener httpListener;
		private static MediaLibrary library;
		private static AdminPage admin;
		private static int port = 8085;

		private static OpenedNATDevice natDevice;
		private static bool openNAT;
		private static bool allowDownloads;

		private static string password = string.Empty;
		private static string externalAddress = "0.0.0.0";

        static void Main(string[] args)
        {
			Console.WriteLine("Version: v1.0.2");

			// get paths
			var sharePaths = new List<string>();
			var showPaths = new List<string>();
			var moviePaths = new List<string>();
			string adminPass = null;
			#if DEBUG && ALLOW_DEBUG_PATH
			if (args.Length == 0)
			{
				password = "abc123";
				sharePaths.Add(Path.Combine(AppContext.BaseDirectory, "../../../../../TestVideos"));
			}
			#endif
			for (int i = 0; i < args.Length; i++)
			{
				string arg = args[i];
				if (arg == "--open-nat")
				{
					openNAT = true;
					continue;
				}
				if (arg == "--allow-downloads")
				{
					allowDownloads = true;
					continue;
				}
				const string showsPrefix = "-shows:";
				const string moviesPrefix = "-movies:";
				bool shows = arg.StartsWith(showsPrefix, StringComparison.Ordinal);
				if (shows || arg.StartsWith(moviesPrefix, StringComparison.Ordinal))
				{
					string prefix = shows ? showsPrefix : moviesPrefix;
					string path = arg[prefix.Length..];
					if (string.IsNullOrWhiteSpace(path))
					{
						Console.Error.WriteLine($"Expected a folder path. Use {prefix}<folder-path>.");
						Environment.ExitCode = 1;
						return;
					}
					sharePaths.Add(path);
					(shows ? showPaths : moviePaths).Add(path);
					continue;
				}
				if (!arg.StartsWith("--"))
				{
					sharePaths.Add(arg);
					continue;
				}
				if (arg is not ("--port" or "--pass" or "--admin-pass"))
				{
					Console.Error.WriteLine("Unknown option. Use -shows:<folder>, -movies:<folder>, --open-nat, --allow-downloads, --port <number>, --pass <password> or --admin-pass <password>.");
					Environment.ExitCode = 1;
					return;
				}

				string value = args.ElementAtOrDefault(++i);
				if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--"))
				{
					Console.Error.WriteLine($"Expected a value after {arg}.");
					Environment.ExitCode = 1;
					return;
				}
				if (arg == "--pass") password = value;
				else if (arg == "--admin-pass") adminPass = value;
				else if (!int.TryParse(value, out port) || port is < 1 or > 65535)
				{
					Console.Error.WriteLine("Expected a port between 1 and 65535.");
					Environment.ExitCode = 1;
					return;
				}
			}

			if (sharePaths.Count == 0)
			{
				Console.WriteLine("No share paths");
				return;
			}

			library = new MediaLibrary(sharePaths, showPaths, moviePaths);
			if (adminPass != null) admin = new AdminPage(adminPass, library);

			// start http thread
			Console.WriteLine("Type 'q' to exit");
			httpThreadAlive = true;
            httpThread = new Thread(HttpThread);
            httpThread.IsBackground = false;// let http thread dispose correctly
            httpThread.Start();

			// handle events
			while (httpThreadAlive)
			{
				string value = Console.ReadLine();
				if (value == "q") break;
				else Console.WriteLine("Invalid command");
			}

			// shutdown
			httpThreadAlive = false;
			if (httpListener != null && httpListener.IsListening)
			{
				try
				{
					httpListener.Close();
				}
				catch { }
			}

			if (natDevice != null)
			{
				NATUtils.ClosePort(natDevice);
				Console.WriteLine("NAT closed");
			}
        }

        private static async void HttpThread(object obj)
        {
			// get external address
			GetExternalIPAddress();
			var externalRefreshTime = TimeSpan.FromHours(24);
			var timer = new System.Threading.Timer(GetExternalIPAddress_Timer, null, externalRefreshTime, externalRefreshTime);

            // find specific endpoint
			#if DEBUG
			string address = "localhost";
			#else
			string address = "+";
			/*foreach (var i in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (i.OperationalStatus == OperationalStatus.Up && !i.IsReceiveOnly)
				{
					var p = i.GetIPProperties();
					if (p.GatewayAddresses.Count == 0) continue;// skip virtual connections
					foreach (var a in p.UnicastAddresses)
					{
						Console.WriteLine("Found address " + a.Address.ToString());
						var ipAddress = a.Address;
						if (ipAddress.AddressFamily == AddressFamily.InterNetworkV6) continue;
						if (ipAddress.Equals(IPAddress.Loopback) || ipAddress.Equals(IPAddress.IPv6Loopback)) continue;
						address = a.Address.ToString();
						break;
					}
				}
			}*/
			#endif

			// open NAT for port
			if (openNAT)
			{
				try
				{
					natDevice = NATUtils.OpenPort(true, true, port, 60 * 60 * 8, "SimpleMediaShare");
				}
				catch (Exception e)
				{
					Console.WriteLine("Failed to open NAT" + e.ToString());
				}
			}

			// format URL
			address = $"http://{address}:{port}/";

			// create and start the HTTP listener
			Console.WriteLine("Listening on " + address);
			try
			{
				httpListener = new HttpListener();
				httpListener.Prefixes.Add(address);
				httpListener.Start();
			}
			catch (Exception e)
			{
				Console.WriteLine("Failed to start HTTP listener" + e.ToString());
				goto SHUTDOWN;
			}

			// handle requests
			while (httpThreadAlive)
			{
				try
				{
					// get the incoming request
					var context = await httpListener.GetContextAsync();
					if (context == null || context.Request == null) continue;

					ProcessRequest(context);
				}
				catch (Exception e)
				{
					Console.WriteLine(e.Message);
				}
			}

			// shutdown
			SHUTDOWN:;
			timer.Dispose();
			httpThreadAlive = false;
        }

        private static async void ProcessRequest(HttpListenerContext context)
		{
			try
			{
				HttpListenerRequest request = context.Request;
				HttpListenerResponse response = context.Response;
				response.StatusCode = (int)HttpStatusCode.OK;// default ok

				try
				{
					response.AddHeader("Referrer-Policy", "no-referrer");
					response.AddHeader("X-Content-Type-Options", "nosniff");
					string route = request.Url.AbsolutePath;
					string download = request.QueryString["download"];
					string folder = request.QueryString["files"];
					string thumbnail = request.QueryString["thumbnail"];
					if (route == "/admin" || route.StartsWith("/admin/"))
					{
						if (admin != null) await admin.HandleAsync(context);
						else if (route == "/admin/session" && request.HttpMethod == "GET")
							await WebFiles.JsonAsync(response, false, WebJson.Default.Boolean);
						else response.StatusCode = 404;
						return;
					}
					if (download == null && folder == null && thumbnail == null)
					{
						await WebFiles.ServeAsync(response, route);
						return;
					}
					if ((request.QueryString["pass"] ?? "") != password)
					{
						response.StatusCode = 401;
						return;
					}
					if (folder != null)
					{
						string address;
						lock (httpThread) address = externalAddress;
						// Directory enumeration and folder artwork checks can wait on a sleeping drive.
						var listing = await Task.Run(() => library.List(folder, address, admin != null, allowDownloads));
						await WebFiles.JsonAsync(response, listing, WebJson.Default.Listing);
					}
					else if (thumbnail != null)
					{
						response.Headers["Cache-Control"] = "private, no-cache";
						await WebFiles.SendAsync(response, library.Thumbnail(thumbnail), "image/jpeg");
					}
					else
					{
						string requestQuePath = library.Resolve(download);
						Console.WriteLine($"({DateTime.Now}) Requested to download or stream file: '{requestQuePath}'");

						// serve file to client
						using (var fileStream = new FileStream(requestQuePath, FileMode.Open, FileAccess.Read, FileShare.Read))
						{
							// handle range requests
							string rangeHeader = request.Headers["Range"];
							if (!string.IsNullOrEmpty(rangeHeader))
							{
								// read range
								long totalLength = fileStream.Length;
								string[] range = rangeHeader.Replace("bytes=", "").Split('-');
								if (range.Length == 0)
								{
									response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
									Console.WriteLine($"No values in range request");
									return;
								}
								long start = long.Parse(range[0]);
								long end = (range.Length >= 2 && !string.IsNullOrEmpty(range[1])) ? long.Parse(range[1]) : (totalLength - 1);

								Console.WriteLine($"Range requested startIndex:{start} endIndex:{end} fileSize:{totalLength}");
								if (start >= totalLength || end >= totalLength || start >= end)
								{
									Console.WriteLine($"Invalid range request");
									response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
									response.AddHeader("Content-Range", $"bytes */{totalLength}");
									return;
								}

								// Set the response headers
								response.StatusCode = (int)HttpStatusCode.PartialContent;
								response.ContentType = "application/octet-stream";
								response.ContentLength64 = (end - start) + 1;
								response.AddHeader("Content-Range", $"bytes {start}-{end}/{totalLength}");
								response.AddHeader("Accept-Ranges", "bytes");
								string filename = Path.GetFileName(requestQuePath).Replace('’', '\'');
								filename = Regex.Replace(filename, @"[^\x20-\x7E]", "_");
								response.AddHeader("Content-Disposition", $"attachment; filename=\"{filename}\"");

								// Copy the file stream to the response output stream
								const int bufferSize = 1024 * 1024 * 32;// 32mb
								fileStream.Seek(start, SeekOrigin.Begin);
								long read = start, endRead = end + 1;

								#if USE_STREAM_THREADS
								var lockObj = new object();

								int bufferSwap = 0;
								var bufferSizes = new int[2];
								var buffers = new byte[2][];
								buffers[0] = new byte[bufferSize];
								buffers[1] = new byte[bufferSize];

								bool readThreadAlive = false;
								void ReadThread(object obj)
								{
									try
									{
										var buffer = buffers[bufferSwap];
										int size = (int)Math.Min(buffer.LongLength, endRead - read);
										bufferSizes[bufferSwap] = fileStream.Read(buffer, 0, size);
										if (bufferSizes[bufferSwap] <= 0) throw new Exception("Read zero bytes");
										read += bufferSizes[bufferSwap];
										bufferSwap = 1 - bufferSwap;// swap buffer
									}
									catch (Exception e)
									{
										Console.WriteLine($"({DateTime.Now}) '{e.Message}'");
									}
									readThreadAlive = false;
								}

								Thread readThread;
								void LoadNextChunk()
								{
									var buffer = buffers[bufferSwap];
									int size = (int)Math.Min(buffer.LongLength, endRead - read);
									Console.WriteLine($"({DateTime.Now}) Reading chunk: Offset:{read} Size:{size} '{filename}'");

									readThread = new Thread(ReadThread);
									readThread.IsBackground = true;
									readThread.Priority = ThreadPriority.Lowest;
									readThreadAlive = true;
									readThread.Start();
								}

								LoadNextChunk();// load first chunk
								long write = start;
								while (write < endRead)
								{
									// wait for data chunk
									while (readThreadAlive) await Task.Yield();

									// pre-load next chunk
									int bufferSwapWrite = 1 - bufferSwap;
									long lastRead = read;
									LoadNextChunk();

									// write last data chunk
									var buffer = buffers[bufferSwapWrite];
									int size = bufferSizes[bufferSwapWrite];
									Console.WriteLine($"({DateTime.Now}) Writing chunk: Offset:{lastRead} Size:{size} '{filename}'");
									await response.OutputStream.WriteAsync(buffer, 0, size);
									write += size;
								}
								#else
								var buffer = new byte[bufferSize];
								do
								{
									int size = fileStream.Read(buffer, 0, (int)Math.Min(buffer.LongLength, endRead - read));// blast read here instead of async read to avoid IO lag
									if (size <= 0) break;
									read += size;
									await response.OutputStream.WriteAsync(buffer, 0, size);
								} while (read < endRead);
								#endif

								Console.WriteLine($"({DateTime.Now}) Stream finished");
							}
							else// normal download request
							{
								Console.WriteLine($"({DateTime.Now}) Full download...");

								// Set the response headers
								response.ContentType = "application/octet-stream";
								response.ContentLength64 = fileStream.Length;
								response.AddHeader("Content-Disposition", $"attachment; filename=\"{Path.GetFileName(requestQuePath)}\"");

								// Copy the file stream to the response output stream
								await fileStream.CopyToAsync(response.OutputStream);
								Console.WriteLine($"({DateTime.Now}) Download complete!");
							}
						}
					}
				}
				catch (Exception e)
				{
					Console.WriteLine($"({DateTime.Now}) '{e.Message}'");
					response.StatusCode = e switch
					{
						FileNotFoundException or DirectoryNotFoundException => 404,
						UnauthorizedAccessException => 403,
						ArgumentException => 400,
						_ => 500
					};
				}
				finally
				{
					// always close the output stream
					response.Close();
				}
			}
			catch (Exception e)
			{
				Console.WriteLine($"({DateTime.Now}) '{e.Message}'");
			}
		}

		private static void GetExternalIPAddress_Timer(object sender)
        {
            GetExternalIPAddress();
        }

		private static async void GetExternalIPAddress()
		{
			Console.WriteLine($"({DateTime.Now}) Getting external address...");
			using (var httpClient = new HttpClient())
			{
				try
				{
					var response = await httpClient.GetAsync("https://api.ipify.org");
					response.EnsureSuccessStatusCode();
					string result = await response.Content.ReadAsStringAsync();
					lock (httpThread) externalAddress = result;
				}
				catch (Exception ex)
				{
					Console.WriteLine($"({DateTime.Now}) Failed to get external address: " + ex.Message);
					lock (httpThread) externalAddress = "0.0.0.0";
				}
			}
			Console.WriteLine($"({DateTime.Now}) External address: " + externalAddress);
		}
    }
}
