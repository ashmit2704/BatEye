using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;

// Only the trace reader needs Windows trace privileges. The tray and keyboard
// shortcuts stay in the original process. PID zero pauses collection while
// keeping the approved helper available until the tray app closes the pipe.
internal sealed class ElevatedFrameTrace
{
    private const string PipePrefix = "BatEye-FPS-";
    private readonly object gate = new object();
    private volatile bool stopped, finished;
    private uint target;
    private bool pausePending;
    private Sample latest;

    internal bool Finished { get { return finished; } }

    private sealed class Sample
    {
        internal int Rate;
        internal long Timestamp;
    }

    internal ElevatedFrameTrace()
    {
        Task.Run((Action)Connect);
    }

    internal int? RateFor(uint pid)
    {
        lock (gate)
        {
            if (target != pid)
            {
                target = pid;
                latest = null;
                if (pid == 0) pausePending = true;
                System.Threading.Monitor.Pulse(gate);
            }
            if (latest == null || latest.Rate < 0 ||
                Stopwatch.GetTimestamp() - latest.Timestamp > Stopwatch.Frequency) return null;
            return latest.Rate;
        }
    }

    internal void Pause() { RateFor(0); }

    internal void Stop()
    {
        lock (gate)
        {
            stopped = true;
            System.Threading.Monitor.Pulse(gate);
        }
    }

    private void Connect()
    {
        string token = Guid.NewGuid().ToString("N");
        try
        {
            using (var pipe = new NamedPipeServerStream(PipePrefix + token, PipeDirection.InOut,
                1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                if (stopped) return;
                var start = new ProcessStartInfo(Application.ExecutablePath, "--fps-trace " + token)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var helper = Process.Start(start))
                {
                    if (helper == null || stopped) return;
                    var connection = pipe.WaitForConnectionAsync();
                    if (!connection.Wait(5000)) return;
                    using (var reader = new BinaryReader(pipe))
                    using (var writer = new BinaryWriter(pipe))
                    {
                        while (true)
                        {
                            uint pid;
                            lock (gate)
                            {
                                while (!stopped && !pausePending && target == 0)
                                    System.Threading.Monitor.Wait(gate);
                                if (stopped) return;
                                pid = pausePending ? 0 : target;
                                pausePending = false;
                            }
                            writer.Write(pid);
                            writer.Flush();
                            int rate = reader.ReadInt32();
                            lock (gate)
                            {
                                if (pid == 0 || pid != target || pausePending || stopped) continue;
                                latest = new Sample { Rate = rate, Timestamp = Stopwatch.GetTimestamp() };
                                System.Threading.Monitor.Wait(gate, 100);
                            }
                        }
                    }
                }
            }
        }
        catch (Win32Exception error) { Debug.WriteLine(error); } // Includes a declined UAC prompt.
        catch (IOException error) { Debug.WriteLine(error); }
        catch (UnauthorizedAccessException error) { Debug.WriteLine(error); }
        catch (InvalidOperationException error) { Debug.WriteLine(error); }
        finally { finished = true; }
    }

    internal static void Serve(string token)
    {
        Guid id;
        if (!Guid.TryParseExact(token, "N", out id)) return;
        string path = PresentMonCapture.ConsolePath();
        if (path == null) return;
        try
        {
            using (var pipe = new NamedPipeClientStream(".", PipePrefix + id.ToString("N"), PipeDirection.InOut,
                PipeOptions.None, TokenImpersonationLevel.Anonymous))
            {
                pipe.Connect(3000);
                // The elevated helper only launches the pinned Intel 2.6.1 console.
                using (var binary = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    using (var sha = SHA256.Create())
                    {
                        string hash = BitConverter.ToString(sha.ComputeHash(binary)).Replace("-", "");
                        if (hash != "809C339627136CB618B1C702A330045614D90BED42A9A4C74F0D817D8142845A") return;
                    }
                    PresentMonCapture trace = null;
                    try
                    {
                        using (var reader = new BinaryReader(pipe))
                        using (var writer = new BinaryWriter(pipe))
                        {
                            while (true)
                            {
                                uint pid = reader.ReadUInt32();
                                if (pid == 0)
                                {
                                    if (trace != null) trace.Stop(wait: true);
                                    trace = null;
                                }
                                else if (trace == null)
                                {
                                    trace = PresentMonCapture.Start(path);
                                    if (trace == null) return;
                                }
                                writer.Write(trace == null ? -1 : trace.RateFor(pid) ?? -1);
                                writer.Flush();
                            }
                        }
                    }
                    finally { if (trace != null) trace.Stop(wait: true); }
                }
            }
        }
        catch (IOException error) { Debug.WriteLine(error); } // Parent closed the counter or exited.
        catch (UnauthorizedAccessException error) { Debug.WriteLine(error); }
        catch (TimeoutException error) { Debug.WriteLine(error); }
    }
}
