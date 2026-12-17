using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;

// Each original loop has an entry drawing at frame zero. The generated
// strips connect pairs of entry drawings and can be played in either direction.
internal sealed class PoseTransitions
{
    private const int Dogs = 7, Frames = 91;
    internal const int BankCount = Dogs+Dogs*(Dogs-1)/2;
    private const int StepMs = 20;
    internal const int TimerMs = 12;
    private readonly byte[] exit = new byte[Dogs*Frames];
    private readonly int[,] strip = new int[Dogs,Dogs];
    private readonly int[] left = new int[BankCount], right = new int[BankCount], length = new int[BankCount];
    internal bool Active { get; private set; }
    private long stepDue;

    internal PoseTransitions()
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("OrbArt.zip"))
        using (var pack = new ZipArchive(stream,ZipArchiveMode.Read))
        using (var reader = new BinaryReader(pack.GetEntry("transition-routes.bin").Open()))
        {
            for (int i = 0; i < exit.Length; i++) exit[i] = reader.ReadByte();
            int id = Dogs;
            for (int a = 0; a < Dogs; a++)
                for (int b = a+1; b < Dogs; b++, id++)
                {
                    strip[a,b] = strip[b,a] = id;
                    left[id] = a; right[id] = b; length[id] = reader.ReadByte();
                }
        }
    }

    private int NextToward(int displayed, int target)
    {
        int bank = displayed/Frames, index = displayed%Frames;
        if (bank < Dogs)
        {
            if (index != 0) return bank*Frames + exit[displayed];
            if (bank == target) return displayed;
            int id = strip[bank,target];
            return id*Frames + (bank < target ? 0 : length[id]-1);
        }

        int a = left[bank], b = right[bank];
        // If the task changes mid-strip, leave through the nearer useful
        // endpoint. Reversing walks the same drawings back from this exact pose.
        bool toLeft = target == a || (target != b &&
            index+1+length[strip[a,target]] <= length[bank]-index+length[strip[b,target]]);
        if (toLeft) return index == 0 ? a*Frames : displayed-1;
        return index == length[bank]-1 ? b*Frames : displayed+1;
    }

    internal int TravelMilliseconds(int displayed, int target)
    {
        if (displayed < 0) return 0;
        int steps = 0;
        while (displayed != target*Frames)
        {
            displayed = NextToward(displayed,target);
            steps++;
        }
        return steps*StepMs;
    }

    internal int Advance(int displayed, int desired, bool restarted, long now, out bool arrived)
    {
        arrived = false;
        if (displayed < 0) { Active = false; return desired; }
        int target = desired/Frames;
        if (!Active)
        {
            if (displayed/Frames == target && (!restarted || displayed%Frames == 0)) return desired;
            Active = true;
            stepDue = now;
        }
        if (now < stepDue) return displayed;
        // Keep the planned cadence across fractional Windows timer ticks.
        // After a stall, advance only one drawing per repaint.
        int next = NextToward(displayed,target);
        stepDue = Math.Max(stepDue+StepMs, now+1);
        if (next == target*Frames) { Active = false; arrived = true; }
        return next;
    }
}
