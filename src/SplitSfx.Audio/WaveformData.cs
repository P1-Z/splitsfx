namespace SplitSfx.Audio;

public sealed record WaveformData(double DurationSeconds, int SampleRate, int Channels, short[] Minimums, short[] Maximums)
{
    public int PeakCount => Minimums.Length;
}
