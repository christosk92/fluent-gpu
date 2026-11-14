namespace FluentGpu.Text;

/// <summary>Glyph upload reserve sizing. Banks start at the warm floor: the backend sizes a cold first paint's bank to
/// the band it dirtied before recording any copy, so no generous reserve is allocated up front; a warm, clean atlas returns
/// a grown bank after the backend's submitted-frame idle window. Resource replacement still requires that bank's fence.</summary>
public static class GlyphStagingPolicy
{
    public const int InitialRows = WarmRows;
    public const int WarmRows = 256;
    public const int MaxRows = 2048;

    public static int AfterIdle(int rows, int cleanFrames, int idleThreshold)
        => cleanFrames >= idleThreshold && rows > WarmRows ? WarmRows : rows;

    public static int ForDemand(int rows, int wantedRows)
    {
        while (rows < wantedRows && rows < MaxRows) rows <<= 1;
        return rows > MaxRows ? MaxRows : rows;
    }
}
