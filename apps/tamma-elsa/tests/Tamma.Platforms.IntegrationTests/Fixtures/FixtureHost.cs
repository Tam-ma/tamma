using System.Diagnostics;

namespace Tamma.Platforms.IntegrationTests.Fixtures;

internal static class FixtureHost
{
    // Keep the same log across a restored host's restart.
    public static Process Start(ProcessStartInfo info, StreamWriter log)
    {
        var process = new Process { StartInfo = info };
        void LogLine(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is not null)
            {
                lock (log) log.WriteLine(args.Data);
            }
        }
        process.OutputDataReceived += LogLine;
        process.ErrorDataReceived += LogLine;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }
}
