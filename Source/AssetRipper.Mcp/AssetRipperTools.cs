using AssetRipper.Assets;
using AssetRipper.Assets.Collections;
using AssetRipper.Export.PrimaryContent;
using AssetRipper.GUI.Web;
using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Extensions;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

namespace AssetRipper.Mcp;

[McpServerToolType]
public static class AssetRipperTools
{
	private static readonly SemaphoreSlim Gate = new(1, 1);
	private static readonly JsonSerializerOptions ManifestJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
	private static readonly JsonSerializerOptions IndentedManifestJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
	private const int MaximumPageSize = 100;
	private const int MaximumJsonCharacters = 100_000;

	[McpServerTool(Name = "status"), Description("Report whether AssetRipper has loaded a game and summarize its assets.")]
	public static async Task<string> Status()
	{
		await Gate.WaitAsync();
		try
		{
			return GetStatus();
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "load_paths"), Description("Load and process one or more Unity game folders or asset files. Replaces the previously loaded game.")]
	public static async Task<string> LoadPaths([Description("Absolute paths to existing game folders or asset files.")] string[] paths)
	{
		ArgumentNullException.ThrowIfNull(paths);
		if (paths.Length == 0 || paths.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || (!File.Exists(path) && !Directory.Exists(path))))
		{
			throw new ArgumentException("Supply at least one absolute path to an existing file or directory.", nameof(paths));
		}

		await Gate.WaitAsync();
		try
		{
			GameFileLoader.LoadAndProcess(paths.Select(Path.GetFullPath).ToArray());
			return GetStatus();
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "list_collections"), Description("List loaded asset collections with stable indexes for this loaded game.")]
	public static async Task<string> ListCollections(
		[Description("Zero-based index of the first collection.")] int offset = 0,
		[Description("Number of collections to return, from 1 to 100.")] int limit = 50)
	{
		ValidatePage(offset, limit);
		await Gate.WaitAsync();
		try
		{
			EnsureLoaded();
			AssetCollection[] collections = GameFileLoader.GameBundle.FetchAssetCollections().ToArray();
			return JsonSerializer.Serialize(new
			{
				total = collections.Length,
				offset,
				collections = collections.Skip(offset).Take(limit).Select((collection, index) => new
				{
					index = offset + index,
					collection.Name,
					collection.FilePath,
					assetCount = collection.Count,
					unityVersion = collection.Version.ToString(),
				}).ToArray(),
			});
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "search_assets"), Description("Search loaded assets by name or class, returning paged results and collection indexes.")]
	public static async Task<string> SearchAssets(
		[Description("Case-insensitive text to find in an asset name or class. Use a class filter to narrow results.")] string query,
		[Description("Zero-based index of the first matching asset.")] int offset = 0,
		[Description("Number of assets to return, from 1 to 100.")] int limit = 50,
		[Description("Optional exact class name filter, case-insensitive.")] string? className = null)
	{
		ValidatePage(offset, limit);
		if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(className))
		{
			throw new ArgumentException("Supply a query or className.");
		}

		await Gate.WaitAsync();
		try
		{
			EnsureLoaded();
			List<object> page = [];
			int total = 0;
			int collectionIndex = 0;
			foreach (AssetCollection collection in GameFileLoader.GameBundle.FetchAssetCollections())
			{
				foreach (IUnityObjectBase asset in collection)
				{
					if (!string.IsNullOrWhiteSpace(className) && !asset.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}

					string name = asset.GetBestName();
					if (!string.IsNullOrWhiteSpace(query)
						&& !name.Contains(query, StringComparison.OrdinalIgnoreCase)
						&& !asset.ClassName.Contains(query, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}

					if (total >= offset && page.Count < limit)
					{
						page.Add(new { collectionIndex, collectionName = collection.Name, asset.PathID, asset.ClassName, name });
					}
					total++;
				}
				collectionIndex++;
			}

			return JsonSerializer.Serialize(new { total, offset, assets = page });
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "read_asset_json"), Description("Read a page of an asset's JSON representation. Use the collection index and path ID returned by search_assets.")]
	public static async Task<string> ReadAssetJson(
		[Description("Collection index returned by list_collections or search_assets.")] int collectionIndex,
		[Description("Asset path ID returned by search_assets.")] long pathId,
		[Description("Character offset in the serialized JSON.")] int offset = 0,
		[Description("Maximum characters to return, from 1 to 100000.")] int maxCharacters = 16000)
	{
		if (collectionIndex < 0 || offset < 0 || maxCharacters is < 1 or > MaximumJsonCharacters)
		{
			throw new ArgumentOutOfRangeException(nameof(offset), "Indexes must be nonnegative, and maxCharacters must be between 1 and 100000.");
		}

		await Gate.WaitAsync();
		try
		{
			EnsureLoaded();
			AssetCollection? collection = GameFileLoader.GameBundle.FetchAssetCollections().ElementAtOrDefault(collectionIndex);
			if (collection is null || !collection.Assets.TryGetValue(pathId, out IUnityObjectBase? asset))
			{
				throw new ArgumentException("Asset not found at the supplied collection index and path ID.");
			}

			using WindowTextWriter writer = new(offset, maxCharacters) { NewLine = "\n" };
			asset.WalkStandard(new DefaultJsonWalker(writer));
			long start = Math.Min(offset, writer.TotalCharacters);
			return JsonSerializer.Serialize(new
			{
				collectionIndex,
				pathId,
				asset.ClassName,
				name = asset.GetBestName(),
				offset = start,
				totalCharacters = writer.TotalCharacters,
				content = writer.Content,
				hasMore = start + writer.Content.Length < writer.TotalCharacters,
			});
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "inspect_shader_bytecode"), Description("Inspect compiled DXBC programs and serialized shader parameter bindings. This does not recover Shader Graph source.")]
	public static async Task<string> InspectShaderBytecode(
		[Description("Collection index returned by search_assets.")] int collectionIndex,
		[Description("Shader path ID returned by search_assets.")] long pathId)
	{
		await Gate.WaitAsync();
		try
		{
			ShaderBytecodeResult result = ShaderBytecodeExtractor.Extract(GetShader(collectionIndex, pathId));
			return JsonSerializer.Serialize(CreateShaderManifest(result), ManifestJsonOptions);
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "extract_shader_bytecode"), Description("Export compiled DXBC files and a binding manifest into a new or empty directory. This does not recover ShaderLab or Shader Graph source.")]
	public static async Task<string> ExtractShaderBytecode(
		[Description("Collection index returned by search_assets.")] int collectionIndex,
		[Description("Shader path ID returned by search_assets.")] long pathId,
		[Description("Absolute path to a new or empty output directory.")] string outputPath)
	{
		if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathFullyQualified(outputPath))
		{
			throw new ArgumentException("Supply an absolute destination directory path.", nameof(outputPath));
		}
		await Gate.WaitAsync();
		try
		{
			IShader shader = GetShader(collectionIndex, pathId);
			ShaderBytecodeResult result = ShaderBytecodeExtractor.Extract(shader);
			if (result.Programs.Count == 0)
			{
				throw new NotSupportedException("No DXBC programs were found in this shader. Its compiled platforms may use another bytecode format.");
			}
			string fullPath = Path.GetFullPath(outputPath);
			if (File.Exists(fullPath) || (Directory.Exists(fullPath) && Directory.EnumerateFileSystemEntries(fullPath).Any()))
			{
				throw new IOException("The destination already contains files. Choose a new or empty directory.");
			}
			if (Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath)) is "Desktop" or "Documents" or "Downloads")
			{
				throw new IOException("Do not export directly into a system directory.");
			}
			Directory.CreateDirectory(fullPath);
			for (int i = 0; i < result.Programs.Count; i++)
			{
				File.WriteAllBytes(Path.Combine(fullPath, ProgramFileName(result.Programs[i], i)), result.Programs[i].Bytes);
			}
			File.WriteAllText(Path.Combine(fullPath, "manifest.json"),
				JsonSerializer.Serialize(CreateShaderManifest(result), IndentedManifestJsonOptions));
			return JsonSerializer.Serialize(new { outputPath = fullPath, programCount = result.Programs.Count, completed = true });
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "export_unity_project"), Description("Export the loaded game as a Unity project into a new or empty directory. Existing contents are never overwritten.")]
	public static Task<string> ExportUnityProject([Description("Absolute destination directory path.")] string outputPath,
		[Description("Non-reference assemblies to export as source. An empty list retains the configured export mode.")] string[]? decompileAssemblies = null)
		=> Export(outputPath, async path =>
		{
			var settings = GameFileLoader.Settings;
			var previous = settings.DecompileAssemblies;
			try
			{
				settings.DecompileAssemblies = new HashSet<string>(decompileAssemblies ?? [], StringComparer.Ordinal);
				await GameFileLoader.ExportUnityProject(path);
			}
			finally { settings.DecompileAssemblies = previous; }
		});

	[McpServerTool(Name = "export_primary_content"), Description("Export primary asset content into a new or empty directory. Existing contents are never overwritten.")]
	public static Task<string> ExportPrimaryContent([Description("Absolute destination directory path.")] string outputPath)
		=> Export(outputPath, GameFileLoader.ExportPrimaryContent);

	[McpServerTool(Name = "export_meshes_glb"), Description("Export the Mesh assets with the given exact names as GLB files (one per asset, <collectionIndex>_<pathId>.glb) into a new or empty directory, with manifest.json listing each mesh's name, submesh count, local AABB, collection and path ID. Names that match no Mesh are listed as missing.")]
	public static async Task<string> ExportMeshesGlb(
		[Description("Exact Mesh asset names (case-sensitive).")] string[] names,
		[Description("Absolute path to a new or empty output directory.")] string outputPath)
	{
		ArgumentNullException.ThrowIfNull(names);
		if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathFullyQualified(outputPath))
		{
			throw new ArgumentException("Supply an absolute destination directory path.", nameof(outputPath));
		}

		await Gate.WaitAsync();
		try
		{
			EnsureLoaded();
			string fullPath = Path.GetFullPath(outputPath);
			if (File.Exists(fullPath) || (Directory.Exists(fullPath) && Directory.EnumerateFileSystemEntries(fullPath).Any()))
			{
				throw new IOException("The destination already contains files. Choose a new or empty directory.");
			}
			Directory.CreateDirectory(fullPath);

			HashSet<string> wanted = new(names, StringComparer.Ordinal);
			HashSet<string> found = new(StringComparer.Ordinal);
			List<object> entries = [];
			int failed = 0;
			int collectionIndex = 0;
			foreach (AssetCollection collection in GameFileLoader.GameBundle.FetchAssetCollections())
			{
				foreach (IUnityObjectBase asset in collection)
				{
					if (asset is not AssetRipper.SourceGenerated.Classes.ClassID_43.IMesh mesh || !wanted.Contains(mesh.Name.String))
					{
						continue;
					}
					string file = $"{collectionIndex}_{asset.PathID}.glb";
					string? error = null;
					try
					{
						SharpGLTF.Scenes.SceneBuilder scene = AssetRipper.Export.Modules.Models.GlbMeshBuilder.Build(mesh);
						using Stream stream = File.Create(Path.Combine(fullPath, file));
						AssetRipper.Export.Modules.Models.GlbWriter.TryWrite(scene, stream, out error);
					}
					catch (Exception ex)
					{
						error = ex.Message;
					}
					if (error is not null)
					{
						failed++;
					}
					found.Add(mesh.Name.String);
					// Meshes that share a name, submesh count and bounds (Valheim: dozens of armour "body"
					// variants) are told apart by their vertex count and, for skinned meshes, bind poses
					// (each variant's bone order differs). Bind poses: 16 floats each, M11..M44.
					int vertexCount = -1;
					float[][]? bindposes = null;
					if (AssetRipper.SourceGenerated.Extensions.MeshData.TryMakeFromMesh(mesh, out AssetRipper.SourceGenerated.Extensions.MeshData data))
					{
						vertexCount = data.Vertices.Length;
						bindposes = data.BindPose?.Select(m => new[]
						{
							m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24,
							m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44,
						}).ToArray();
					}
					entries.Add(new
					{
						name = mesh.Name.String,
						collectionIndex,
						collectionName = collection.Name,
						pathId = asset.PathID,
						file = error is null ? file : null,
						error,
						subMeshCount = mesh.SubMeshes.Count,
						center = new[] { mesh.LocalAABB.Center.X, mesh.LocalAABB.Center.Y, mesh.LocalAABB.Center.Z },
						extent = new[] { mesh.LocalAABB.Extent.X, mesh.LocalAABB.Extent.Y, mesh.LocalAABB.Extent.Z },
						vertexCount,
						subMeshIndexCounts = mesh.SubMeshes.Select(s => s.IndexCount).ToArray(),
						bindposes,
					});
				}
				collectionIndex++;
			}
			string[] missing = wanted.Where(name => !found.Contains(name)).OrderBy(name => name, StringComparer.Ordinal).ToArray();
			File.WriteAllText(Path.Combine(fullPath, "manifest.json"),
				JsonSerializer.Serialize(new { meshes = entries, missing }, IndentedManifestJsonOptions));
			return JsonSerializer.Serialize(new { outputPath = fullPath, exported = entries.Count - failed, failed, missing = missing.Length });
		}
		finally
		{
			Gate.Release();
		}
	}

	[McpServerTool(Name = "reset"), Description("Clear the currently loaded game from this MCP server process.")]
	public static async Task<string> Reset()
	{
		await Gate.WaitAsync();
		try
		{
			GameFileLoader.Reset();
			return GetStatus();
		}
		finally
		{
			Gate.Release();
		}
	}

	private static async Task<string> Export(string outputPath, Func<string, Task> exportAction)
	{
		if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathFullyQualified(outputPath))
		{
			throw new ArgumentException("Supply an absolute destination directory path.", nameof(outputPath));
		}

		await Gate.WaitAsync();
		try
		{
			EnsureLoaded();
			string fullPath = Path.GetFullPath(outputPath);
			if (File.Exists(fullPath) || (Directory.Exists(fullPath) && Directory.EnumerateFileSystemEntries(fullPath).Any()))
			{
				throw new IOException("The destination already contains files. Choose a new or empty directory.");
			}
			if (Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath)) is "Desktop" or "Documents" or "Downloads")
			{
				throw new IOException("Do not export directly into a system directory.");
			}

			await exportAction(fullPath);
			if (!Directory.Exists(fullPath))
			{
				throw new IOException("AssetRipper did not create the export directory.");
			}
			return JsonSerializer.Serialize(new { outputPath = fullPath, completed = true });
		}
		finally
		{
			Gate.Release();
		}
	}

	private static string GetStatus()
	{
		if (!GameFileLoader.IsLoaded)
		{
			return JsonSerializer.Serialize(new { loaded = false });
		}

		return JsonSerializer.Serialize(new
		{
			loaded = true,
			unityVersion = GameFileLoader.GameBundle.GetMaxUnityVersion().ToString(),
			collectionCount = GameFileLoader.GameBundle.FetchAssetCollections().Count(),
			assetCount = GameFileLoader.GameBundle.FetchAssets().Count(),
			resourceCount = GameFileLoader.GameBundle.FetchResourceFiles().Count(),
		});
	}

	private static IShader GetShader(int collectionIndex, long pathId)
	{
		EnsureLoaded();
		if (collectionIndex < 0)
		{
			throw new ArgumentOutOfRangeException(nameof(collectionIndex));
		}
		AssetCollection? collection = GameFileLoader.GameBundle.FetchAssetCollections().ElementAtOrDefault(collectionIndex);
		if (collection is null || !collection.Assets.TryGetValue(pathId, out IUnityObjectBase? asset) || asset is not IShader shader)
		{
			throw new ArgumentException("Shader not found at the supplied collection index and path ID.");
		}
		return shader;
	}

	private static string ProgramFileName(ShaderCompiledProgram program, int index)
		=> $"platform{program.PlatformIndex}.part{program.PartIndex}.{index:D2}.{program.Stage}.dxbc";

	private static object CreateShaderManifest(ShaderBytecodeResult result)
		=> new
		{
			shaderName = result.ShaderName,
			note = "Compiled DXBC and serialized parameter bindings; not original Shader Graph source",
			programs = result.Programs.Select((program, index) => new
			{
				file = ProgramFileName(program, index),
				program.PlatformIndex,
				program.PlatformId,
				program.PartIndex,
				program.BlobOffset,
				program.Stage,
				size = program.Bytes.Length,
				program.Sha256,
			}).ToArray(),
			bindings = result.Bindings,
		};

	private static void EnsureLoaded()
	{
		if (!GameFileLoader.IsLoaded)
		{
			throw new InvalidOperationException("No game is loaded. Call load_paths first.");
		}
	}

	private static void ValidatePage(int offset, int limit)
	{
		if (offset < 0 || limit is < 1 or > MaximumPageSize)
		{
			throw new ArgumentOutOfRangeException(nameof(offset), "offset must be nonnegative and limit must be between 1 and 100.");
		}
	}
}
