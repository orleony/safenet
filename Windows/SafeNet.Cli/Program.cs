using System.Reflection;
using System.Text;
using SafeNet;

Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length == 0 || args is ["--help"] or ["help"])
{
    Console.WriteLine("SafeNet: status | allow [IP | сеть/CIDR | страна] | pause [15m | 90s | restart] | resume | close | panel | menu | config | version");
    return 0;
}
if (args is ["version"])
{
    Console.WriteLine($"SafeNet {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)}");
    return 0;
}
if (args is ["config"])
{
    Console.WriteLine(Path.Combine(CommandPipe.DefaultDirectory, "config.json"));
    return 0;
}
var reply = await CommandPipe.SendAsync(CommandPipe.NameFor(CommandPipe.DefaultDirectory), args);
(reply.Code == 0 ? Console.Out : Console.Error).WriteLine(reply.Text);
return reply.Code;
