using System.Text;

namespace AssetRipper.Mcp;

/// <summary>
/// Counts serialized characters while retaining only the requested window.
/// </summary>
internal sealed class WindowTextWriter(int offset, int maxCharacters) : TextWriter
{
	private readonly StringBuilder content = new(maxCharacters);

	public override Encoding Encoding => Encoding.UTF8;
	public long TotalCharacters { get; private set; }
	public string Content => content.ToString();

	public override void Write(char value)
	{
		Span<char> buffer = stackalloc char[1] { value };
		Write(buffer);
	}

	public override void Write(string? value)
	{
		if (value is not null)
		{
			Write(value.AsSpan());
		}
	}

	public override void Write(char[] buffer, int index, int count)
	{
		Write(buffer.AsSpan(index, count));
	}

	public override void Write(ReadOnlySpan<char> value)
	{
		long start = TotalCharacters;
		long end = start + value.Length;
		long windowEnd = (long)offset + maxCharacters;
		if (end > offset && start < windowEnd)
		{
			int localStart = (int)Math.Max(0, offset - start);
			int length = (int)(Math.Min(end, windowEnd) - start - localStart);
			content.Append(value.Slice(localStart, length));
		}
		TotalCharacters = end;
	}
}
