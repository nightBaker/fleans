using System.Globalization;
using Fleans.Infrastructure.Expressions;

// Started by ExpressionHostPool with the silo's Fleans:Variables:MaxSizeBytes; talks over stdin/stdout.
var maxVariablesBytes = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 1024 * 1024;
using var input = Console.OpenStandardInput();
using var output = Console.OpenStandardOutput();
ExpressionHostServer.Run(input, output, maxVariablesBytes);
