using System;

namespace BnsDatTool;

internal static class Program
{
	private static void Main(string[] args)
	{
		if (args.Length < 2)
		{
			Console.WriteLine("Usage:");
			Console.WriteLine("  bnsdat-cli unpack <file.dat> [64]");
			Console.WriteLine("  bnsdat-cli repack <folder.dat.files> [64]");
			return;
		}

		string cmd = args[0].ToLowerInvariant();
		string target = args[1];
		bool is64 = args.Length > 2 && args[2] == "64";

		var dat = new BNSDat();
		Action<int, int> progress = (done, total) => Console.Write($"\r{done}/{total}");

		if (cmd == "unpack")
		{
			Console.WriteLine($"Unpacking '{target}' (is64={is64})...");
			dat.Extract(target, progress, is64);
			Console.WriteLine();
			Console.WriteLine($"Done. Output: {target}.files\\");
		}
		else if (cmd == "repack")
		{
			int level = 1;
			if (args.Length > 3)
			{
				int.TryParse(args[3], out level);
			}
			Console.WriteLine($"Repacking '{target}' (is64={is64}, level={level})...");
			dat.Compress(target, progress, is64, level);
			Console.WriteLine();
			Console.WriteLine($"Done. Output: {target.Replace(".files", "")}");
		}
		else
		{
			Console.WriteLine($"Unknown command: {cmd}");
		}
	}
}
