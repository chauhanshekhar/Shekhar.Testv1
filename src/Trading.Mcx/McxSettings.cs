namespace Trading.Mcx;

/// <summary>Bound from the "Mcx" section (override via env, e.g. Mcx__ConnectionString). Paper/record only.</summary>
public sealed class McxSettings
{
    public bool Enabled { get; set; } = false;             // paper worker (no strategy yet)
    public bool RecordEnabled { get; set; } = false;       // forward data recorder
    public string[] Symbols { get; set; } = [];             // set in appsettings (array defaults would be appended to, not replaced)
    public TimeSpan SessionOpen { get; set; } = new(9, 0, 0);
    public TimeSpan SessionClose { get; set; } = new(23, 30, 0);
    public int LoopSeconds { get; set; } = 30;

    // Recorder
    public string DataDir { get; set; } = "mcx-data";
    public bool WriteToDb { get; set; } = false;           // also INSERT into Mcx* tables (docs/create-mcx-tables.sql)
    public int SnapshotSeconds { get; set; } = 60;
    public int StrikesEachSide { get; set; } = 10;        // strikes recorded around ATM, per option type
    public int QuoteStrikesEachSide { get; set; } = 2;    // strikes that also get a full quote (depth/volume/OI)
    public int CandleBackfillDays { get; set; } = 55;

    // Groww access. Token is READ ONLY from SystemSettings 'GrowwAccessToken' (same source as the main app).
    public string GrowwBaseUrl { get; set; } = "https://api.groww.in";
    public string ConnectionString { get; set; } = "";     // optional; else the standard ConnectionStrings:DefaultConnection (env ConnectionStrings__DefaultConnection). Never commit
    public string AccessToken { get; set; } = "";          // optional override via env Mcx__AccessToken
}
