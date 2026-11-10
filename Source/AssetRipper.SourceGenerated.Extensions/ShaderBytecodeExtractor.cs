using AssetRipper.SourceGenerated.Classes.ClassID_48;
using AssetRipper.SourceGenerated.Subclasses.SerializedProgramParameters;
using K4os.Compression.LZ4;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AssetRipper.SourceGenerated.Extensions;

/// <summary>
/// Extracts compiled DXBC programs from serialized Shader blobs.
/// This does not recover ShaderLab or Shader Graph source.
/// </summary>
public static class ShaderBytecodeExtractor
{
	private const int MaximumDecompressedBlockSize = 256 * 1024 * 1024;
	private const int MaximumChunkCount = 64;

	public static ShaderBytecodeResult Extract(IShader shader)
	{
		ArgumentNullException.ThrowIfNull(shader);
		if (!shader.Has_CompressedBlob() || shader.CompressedBlob is null)
		{
			throw new NotSupportedException("This shader has no compressed compiled program blob.");
		}

		List<ShaderCompiledProgram> programs = [];
		foreach (ShaderBlobBlock block in GetBlocks(shader))
		{
			byte[] compressed = shader.CompressedBlob;
			if (block.Offset > compressed.Length || block.CompressedLength > compressed.Length - block.Offset)
			{
				throw new InvalidDataException("Shader compressed block lies outside the blob.");
			}
			if (block.DecompressedLength is <= 0 or > MaximumDecompressedBlockSize)
			{
				throw new InvalidDataException("Shader decompressed block size is invalid or too large.");
			}

			byte[] decompressed = new byte[block.DecompressedLength];
			int written = LZ4Codec.Decode(
				compressed.AsSpan(block.Offset, block.CompressedLength), decompressed);
			if (written != decompressed.Length)
			{
				throw new InvalidDataException($"Shader LZ4 block decoded to {written} bytes; expected {decompressed.Length}.");
			}

			for (int offset = 0; offset <= decompressed.Length - 32; offset++)
			{
				if (!IsDxbcAt(decompressed, offset, out int size, out string stage))
				{
					continue;
				}
				byte[] bytes = decompressed.AsSpan(offset, size).ToArray();
				programs.Add(new ShaderCompiledProgram(
					block.PlatformIndex,
					shader.Platforms is { } platforms && block.PlatformIndex < platforms.Count
						? platforms[block.PlatformIndex] : null,
					block.PartIndex, offset, stage, bytes,
					Convert.ToHexStringLower(SHA256.HashData(bytes))));
				offset += size - 1;
			}
		}

		return new ShaderBytecodeResult(shader.Name_R.String, programs, GetBindings(shader));
	}

	private static IEnumerable<ShaderBlobBlock> GetBlocks(IShader shader)
	{
		if (shader.Has_Offsets_AssetList_AssetList_UInt32()
			&& shader.Has_CompressedLengths_AssetList_AssetList_UInt32()
			&& shader.Has_DecompressedLengths_AssetList_AssetList_UInt32())
		{
			var offsets = shader.Offsets_AssetList_AssetList_UInt32!;
			var compressed = shader.CompressedLengths_AssetList_AssetList_UInt32!;
			var decompressed = shader.DecompressedLengths_AssetList_AssetList_UInt32!;
			if (offsets.Count != compressed.Count || offsets.Count != decompressed.Count)
			{
				throw new InvalidDataException("Shader platform block table lengths disagree.");
			}
			for (int platform = 0; platform < offsets.Count; platform++)
			{
				if (offsets[platform].Count != compressed[platform].Count
					|| offsets[platform].Count != decompressed[platform].Count)
				{
					throw new InvalidDataException("Shader block table lengths disagree.");
				}
				for (int part = 0; part < offsets[platform].Count; part++)
				{
					yield return new ShaderBlobBlock(platform, part,
						checked((int)offsets[platform][part]),
						checked((int)compressed[platform][part]),
						checked((int)decompressed[platform][part]));
				}
			}
		}
		else if (shader.Has_Offsets_AssetList_UInt32()
			&& shader.Has_CompressedLengths_AssetList_UInt32()
			&& shader.Has_DecompressedLengths_AssetList_UInt32())
		{
			var offsets = shader.Offsets_AssetList_UInt32!;
			var compressed = shader.CompressedLengths_AssetList_UInt32!;
			var decompressed = shader.DecompressedLengths_AssetList_UInt32!;
			if (offsets.Count != compressed.Count || offsets.Count != decompressed.Count)
			{
				throw new InvalidDataException("Shader platform block table lengths disagree.");
			}
			for (int platform = 0; platform < offsets.Count; platform++)
			{
				yield return new ShaderBlobBlock(platform, 0,
					checked((int)offsets[platform]),
					checked((int)compressed[platform]),
					checked((int)decompressed[platform]));
			}
		}
		else
		{
			throw new NotSupportedException("This shader's compiled blob layout is not supported (Unity 5.5 or newer required).");
		}
	}

	private static bool IsDxbcAt(byte[] blob, int offset, out int size, out string stage)
	{
		size = 0;
		stage = "unknown";
		ReadOnlySpan<byte> span = blob.AsSpan(offset);
		if (!span[..4].SequenceEqual("DXBC"u8))
		{
			return false;
		}
		uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(24, 4));
		uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(28, 4));
		if (declaredSize < 32 || declaredSize > span.Length || chunkCount is 0 or > MaximumChunkCount
			|| 32L + 4L * chunkCount > declaredSize)
		{
			return false;
		}
		ReadOnlySpan<byte> dxbc = span[..checked((int)declaredSize)];
		bool hasShaderChunk = false;
		for (int i = 0; i < chunkCount; i++)
		{
			uint chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(dxbc.Slice(32 + i * 4, 4));
			if (chunkOffset > declaredSize - 8)
			{
				return false;
			}
			ReadOnlySpan<byte> chunk = dxbc[(int)chunkOffset..];
			uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(4, 4));
			if (chunkSize > chunk.Length - 8)
			{
				return false;
			}
			if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
			{
				if (chunkSize < 4)
				{
					return false;
				}
				int programType = (int)(BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(8, 4)) >> 16);
				stage = programType switch
				{
					0 => "pixel",
					1 => "vertex",
					2 => "geometry",
					3 => "hull",
					4 => "domain",
					5 => "compute",
					_ => "unknown",
				};
				hasShaderChunk = true;
			}
		}
		size = (int)declaredSize;
		return hasShaderChunk;
	}

	private static IReadOnlyList<ShaderStageBindings> GetBindings(IShader shader)
	{
		List<ShaderStageBindings> stages = [];
		if (!shader.Has_ParsedForm() || shader.ParsedForm is null)
		{
			return stages;
		}
		for (int subIndex = 0; subIndex < shader.ParsedForm.SubShaders.Count; subIndex++)
		{
			var sub = shader.ParsedForm.SubShaders[subIndex];
			for (int passIndex = 0; passIndex < sub.Passes.Count; passIndex++)
			{
				var pass = sub.Passes[passIndex];
				Dictionary<int, string> names = [];
				foreach (var entry in pass.NameIndices)
				{
					names[entry.Value] = entry.Key.String;
				}
				AddStage("vertex", pass.ProgVertex?.CommonParameters);
				AddStage("fragment", pass.ProgFragment?.CommonParameters);

				void AddStage(string name, ISerializedProgramParameters? parameters)
				{
					if (parameters is null)
					{
						return;
					}
					List<ShaderConstantBufferBinding> buffers = [];
					foreach (var binding in parameters.ConstantBufferBindings)
					{
						var definition = parameters.ConstantBuffers.FirstOrDefault(cb => cb.NameIndex == binding.NameIndex);
						if (definition is null)
						{
							continue;
						}
						List<ShaderParameterBinding> members = [];
						foreach (var vector in definition.VectorParams)
						{
							members.Add(new ShaderParameterBinding(Lookup(vector.NameIndex),
								"vector", vector.OffsetInConstantBuffer, vector.Dim));
						}
						foreach (var matrix in definition.MatrixParams)
						{
							members.Add(new ShaderParameterBinding(Lookup(matrix.NameIndex),
								"matrix", matrix.OffsetInConstantBuffer, matrix.RowCount));
						}
						buffers.Add(new ShaderConstantBufferBinding(binding.Index,
							Lookup(binding.NameIndex), definition.Size, members));
					}
					List<ShaderTextureBinding> textures = [];
					foreach (var texture in parameters.TextureParams)
					{
						textures.Add(new ShaderTextureBinding(texture.Index, Lookup(texture.NameIndex),
							texture.Dim, texture.SamplerIndex));
					}
					stages.Add(new ShaderStageBindings(subIndex, passIndex, name, buffers, textures));
				}

				string Lookup(int index) => names.TryGetValue(index, out string? value) ? value : $"#{index}";
			}
		}
		return stages;
	}

	private sealed record ShaderBlobBlock(int PlatformIndex, int PartIndex, int Offset, int CompressedLength, int DecompressedLength);
}

public sealed record ShaderCompiledProgram(
	int PlatformIndex, uint? PlatformId, int PartIndex, int BlobOffset, string Stage, byte[] Bytes, string Sha256);

public sealed record ShaderParameterBinding(string Name, string Kind, int ByteOffset, int Dimension);
public sealed record ShaderConstantBufferBinding(int Slot, string Name, int Size, IReadOnlyList<ShaderParameterBinding> Parameters);
public sealed record ShaderTextureBinding(int Slot, string Name, int Dimension, int SamplerSlot);
public sealed record ShaderStageBindings(
	int SubShaderIndex, int PassIndex, string Stage,
	IReadOnlyList<ShaderConstantBufferBinding> ConstantBuffers,
	IReadOnlyList<ShaderTextureBinding> Textures);
public sealed record ShaderBytecodeResult(
	string ShaderName, IReadOnlyList<ShaderCompiledProgram> Programs,
	IReadOnlyList<ShaderStageBindings> Bindings);
