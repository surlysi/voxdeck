using System.Windows;

namespace Mixer;

public partial class App : Application
{
    Mutex? single;

    void OnStart(object sender, StartupEventArgs e)
    {
        if (e.Args.Length > 0 && e.Args[0] is "--selftest" or "--render")
        {
            int code = 1;
            try { code = Task.Run(() => e.Args[0] == "--render" ? SelfTest.Render(e.Args) : SelfTest.Run(e.Args.ElementAtOrDefault(1))).Result; }
            catch (Exception x) { Console.WriteLine(x); }
            Console.Out.Flush();
            Environment.Exit(code);
        }
        single = new Mutex(true, "VoxDeck.SingleInstance", out bool first);
        if (!first) { MessageBox.Show("VoxDeck is already running.", "VoxDeck"); Shutdown(); return; }
        new MainWindow().Show();
    }
}
