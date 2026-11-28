using Dsh.Agent;
using Dsh.Boot;
using Dsh.Envira;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-envira")]

namespace Dsh.Envira.Tools;

public sealed class Plugin : IDshPlugin
{
    public Type ConfigType => typeof(EnviraOptions);

    public string[] Inject => [ToolRuntime.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var home = (ctx.GetProp("harnessOptions") as HarnessOptions)?.Home
            ?? (ctx.GetProp("dshHomePath") is string root
                ? new HarnessHome(root)
                : throw new InvalidOperationException("dshHomePath is required for the @deepseek-ai/dsh-envira plugin."));
        var options = config as EnviraOptions ?? new EnviraOptions();
        var proxy = ctx.GetProp(OutboundProxy.PropName) as OutboundProxy;
        var service = new EnviraService(home, options, proxy);
        var provided = ctx.Provide(EnviraService.ServiceName, service);
        var tools = new EnviraTools(service).Register(ctx);
        return new CallbackDisposable(() =>
        {
            tools.Dispose();
            provided.Dispose();
            service.Dispose();
        });
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose();
        }
    }
}
