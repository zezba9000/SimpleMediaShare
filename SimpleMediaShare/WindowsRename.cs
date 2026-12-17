using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SimpleMediaShare;

// A literal colon created by a non-Windows filesystem driver must never be passed
// to a Windows path-based move: it would be interpreted as a stream separator.
static class WindowsRename
{
	private const uint OpenDirectory = 0x02000000;
	private const int FileIdBothDirectoryInfo = 10, FileRenameInfo = 3;

	public static void Move(string parent, string name, string destination)
	{
		// Extended paths preserve trailing dots/spaces and literal DOS device names.
		if (name.IndexOfAny([':', '\\', '/']) < 0)
		{
			if (MoveFileExW(Extended(Path.Join(parent, name)), Extended(destination), 0)) return;
			if (Marshal.GetLastWin32Error() is not (2 or 3 or 123)) throw Failure();
		}
		MoveByShortName(parent, name, destination);
	}

	internal static void MoveByShortName(string parent, string name, string destination)
	{
		parent = Extended(parent);
		using var directory = CreateFileW(parent, 1 /* FILE_LIST_DIRECTORY */, FileShare.ReadWrite | FileShare.Delete,
			0, FileMode.Open, OpenDirectory, 0);
		if (directory.IsInvalid) throw Failure();
		string alias = FindShortName(directory, name);
		using var file = CreateFileW(Path.Join(parent, alias), 0x10080 /* DELETE | FILE_READ_ATTRIBUTES */,
			FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, OpenDirectory | 0x00200000 /* OPEN_REPARSE_POINT */, 0);
		if (file.IsInvalid) throw Failure();

		// Make sure the short alias still refers to the enumerated long name.
		var actual = new StringBuilder(32768);
		uint length = GetFinalPathNameByHandleW(file, actual, actual.Capacity, 0);
		if (length == 0 || length >= actual.Capacity) throw Failure();
		if (!actual.ToString().EndsWith("\\" + name, StringComparison.Ordinal))
			throw new IOException("Could not verify the original Windows filename.");

		// FILE_RENAME_INFO: ReplaceIfExists=false, RootDirectory=NULL, byte length, UTF-16 name.
		int lengthOffset = 2 * IntPtr.Size;
		byte[] target = Encoding.Unicode.GetBytes(Extended(destination));
		byte[] info = new byte[lengthOffset + sizeof(int) + target.Length + sizeof(char)];
		BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), target.Length);
		target.CopyTo(info, lengthOffset + sizeof(int));
		if (!SetFileInformationByHandle(file, FileRenameInfo, info, info.Length)) throw Failure();
	}

	private static string Extended(string path) => path.StartsWith(@"\\?\") ? path
		: path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

	private static string FindShortName(SafeFileHandle directory, string name)
	{
		var buffer = new byte[64 * 1024];
		while (GetFileInformationByHandleEx(directory, FileIdBothDirectoryInfo, buffer, buffer.Length))
		{
			// FILE_ID_BOTH_DIR_INFO is a linked list of variable-size records.
			int offset = 0;
			while (true)
			{
				int bytes = BitConverter.ToInt32(buffer, offset + 60);
				if (Encoding.Unicode.GetString(buffer, offset + 104, bytes) == name)
				{
					int aliasBytes = buffer[offset + 68];
					if (aliasBytes is < 2 or > 24)
						throw new IOException("Windows has no usable short name for this entry. Run the repair on Linux.");
					return Encoding.Unicode.GetString(buffer, offset + 70, aliasBytes);
				}
				int next = BitConverter.ToInt32(buffer, offset);
				if (next == 0) break;
				offset += next;
			}
		}
		throw Failure();
	}

	private static IOException Failure() => new(new Win32Exception(Marshal.GetLastWin32Error()).Message);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool MoveFileExW(string source, string destination, uint flags);
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
		FileMode mode, uint flags, nint template);
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, [Out] byte[] data, int size);
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, int size, uint flags);
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, byte[] data, int size);
}
