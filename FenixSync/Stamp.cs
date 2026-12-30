namespace FenixSync;

// Time of a change, and who made it. Later wins, at the same time, the PC that started first.
public readonly record struct Stamp(long T, string By)
{
    public bool Newer(Stamp o) => T != o.T ? T > o.T : string.CompareOrdinal(By, o.By) < 0;
}
