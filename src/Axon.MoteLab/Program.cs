using Axon.MoteLab;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("render", StringComparison.OrdinalIgnoreCase))
        {
            string outDir = args.Length > 1 ? args[1] : @"D:\axon\tasks\mote-preview";
            StillRenderer.RenderAll(outDir);
            Console.WriteLine($"rendered to {outDir}");
            return;
        }

        var app = new System.Windows.Application();
        app.Run(new MoteWindow());
    }
}
