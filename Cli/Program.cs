using System.Text;
using TaskDeck.Core.Remote;

// A console window gets text in Windows' own encoding, everything else UTF-8, whatever code page the PC uses.
if (!Console.IsOutputRedirected) Console.OutputEncoding = Encoding.Unicode;
var utf8 = new UTF8Encoding(false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
using var output = Console.IsOutputRedirected ? new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true } : Console.Out;
using var errors = Console.IsErrorRedirected ? new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true } : Console.Error;
return await CommandLine.Run(args, input, output, errors);
