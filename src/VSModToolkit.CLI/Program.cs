using Microsoft.Extensions.DependencyInjection;
using VSModToolkit.CLI;
using VSModToolkit.Core;

var services = new ServiceCollection()
    .AddVsModToolkitCore()
    .BuildServiceProvider();

var runner = new CliRunner(services);
var result = runner.Execute(args);

if (!string.IsNullOrEmpty(result.Output))
{
    if (result.ExitCode == 0)
        Console.WriteLine(result.Output);
    else
        Console.Error.WriteLine(result.Output);
}

return result.ExitCode;
