// SysManager · PowerShellRunnerLoadTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Reflection;
using System.Runtime.Loader;

namespace SysManager.Tests;

/// <summary>
/// Building a <see cref="SysManager.Services.PowerShellRunner"/> does not load PowerShell (#2852).
/// </summary>
/// <remarks>
/// The container builds a runner for each service that takes one, several of them before the first frame, and the
/// constructor loaded System.Management.Automation, 7.7 MB that the release decompresses into memory, although no
/// script had run. The check loads SysManager into a context of its own that writes down every assembly it is asked
/// for, so it holds whatever the test host has loaded already.
/// </remarks>
public class PowerShellRunnerLoadTests
{
    private const string PowerShell = "System.Management.Automation";

    private sealed class RecordingContext() : AssemblyLoadContext(nameof(PowerShellRunnerLoadTests), isCollectible: true)
    {
        public List<string> Requested { get; } = [];

        // Asked first for every assembly this context has not loaded itself; null hands it on to the default context.
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            lock (Requested) Requested.Add(assemblyName.Name ?? "");
            return null;
        }
    }

    [Fact]
    public void TheRunnerTheAppBuilds_LoadsNoPowerShell_UntilItIsAskedForIt()
    {
        var context = new RecordingContext();
        try
        {
            var app = context.LoadFromAssemblyPath(typeof(SysManager.Services.PowerShellRunner).Assembly.Location);
            var runner = app.GetType("SysManager.Services.PowerShellRunner", throwOnError: true)!;

            using (var built = (IDisposable)Activator.CreateInstance(runner)!)
                Assert.DoesNotContain(PowerShell, context.Requested);

            // And the context does see a request for it: the constructor tests use, which takes runspace hooks,
            // loads it, as every constructor did before.
            var withHooks = runner.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(c => c.GetParameters().Any(p => p.Name == "openRunspace"));
            var arguments = withHooks.GetParameters()
                .Select(p => p.Name == "scheduleProcessStart" ? new Func<Action, Task>(Task.Run) : p.DefaultValue)
                .ToArray();
            using (var hooked = (IDisposable)withHooks.Invoke(arguments))
                Assert.Contains(PowerShell, context.Requested);
        }
        finally
        {
            context.Unload();
        }
    }
}
