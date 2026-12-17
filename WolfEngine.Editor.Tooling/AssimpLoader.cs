using System.Runtime.InteropServices;
using Silk.NET.Assimp;
using File = System.IO.File;

namespace WolfEngine.Importing;

/// <summary>
/// Loads the native Assimp library. Silk.NET looks for it under <c>runtimes/&lt;RID&gt;/native</c> using the runtime
/// identifier the .NET runtime reports, but a .NET runtime built by a Linux distribution reports a distribution
/// identifier such as <c>ubuntu.26.04-x64</c>, for which the NuGet package has no folder, so the library is not found.
/// This looks in the reported identifier's folder, then the portable one (<c>linux-x64</c>, <c>osx-arm64</c>,
/// <c>win-x64</c>), then next to the application, as a published build lays it out, and only then falls back to
/// Silk.NET's own search.
/// </summary>
internal static class AssimpLoader
{
	public static Assimp Load()
	{
		var libraryPath = FindLibrary();
		if (libraryPath is null)
		{
			return Assimp.GetApi();
		}

		return new Assimp(Assimp.CreateDefaultContext(libraryPath));
	}

	private static string? FindLibrary()
	{
		var fileName = GetLibraryFileName();
		if (fileName is null) return null;

		var baseDirectory = AppContext.BaseDirectory;
		var candidates = new List<string>
		{
			Path.Combine(baseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", fileName)
		};

		var portableIdentifier = GetPortableRuntimeIdentifier();
		if (portableIdentifier is not null)
		{
			candidates.Add(Path.Combine(baseDirectory, "runtimes", portableIdentifier, "native", fileName));
		}

		candidates.Add(Path.Combine(baseDirectory, fileName));

		return candidates.FirstOrDefault(File.Exists);
	}

	private static string? GetLibraryFileName()
	{
		if (OperatingSystem.IsWindows())
		{
			return Environment.Is64BitProcess ? "Assimp64.dll" : "Assimp32.dll";
		}

		if (OperatingSystem.IsMacOS())
		{
			return "libassimp.5.dylib";
		}

		if (OperatingSystem.IsLinux())
		{
			return "libassimp.so.5";
		}

		return null;
	}

	private static string? GetPortableRuntimeIdentifier()
	{
		var operatingSystem = OperatingSystem.IsWindows()
			? "win"
			: OperatingSystem.IsMacOS()
				? "osx"
				: OperatingSystem.IsLinux()
					? "linux"
					: null;
		if (operatingSystem is null) return null;

		var architecture = RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => "x64",
			Architecture.Arm64 => "arm64",
			Architecture.X86 => "x86",
			Architecture.Arm => "arm",
			_ => null
		};
		if (architecture is null) return null;

		return operatingSystem + "-" + architecture;
	}
}
