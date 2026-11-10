using AssetRipper.Import.Logging;

namespace AssetRipper.Mcp;

internal sealed class StderrLogger : ILogger
{
	public void Log(LogType type, LogCategory category, string message)
	{
		Console.Error.WriteLine($"{type} {category}: {message}");
	}

	public void BlankLine(int numLines)
	{
		for (int i = 0; i < numLines; i++)
		{
			Console.Error.WriteLine();
		}
	}
}
