using System.Windows;

namespace Synapse.Desktop;

public partial class App : Application
{
    public static string? CustomDataRoot { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (string.Equals(e.Args[i], "--data-root", StringComparison.OrdinalIgnoreCase))
                CustomDataRoot = e.Args[i + 1];
        }
        base.OnStartup(e);
    }
}
