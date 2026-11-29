-- create-mcx-tables.sql
-- Tables for the MCX forward-data recorder (Trading.Mcx). NEW tables only: nothing existing is
-- altered or dropped. Idempotent (safe to re-run). NOT executed by Claude - run it yourself on the
-- database you want (e.g. TradingDB_Paper first).
--
-- Times: TickTime/QuoteTime are IST (project convention). CandleTimeUtc is UTC (same as Candles.CandleTime).

------------------------------------------------------------------------------------------------
-- 1) McxTicks : one LTP per contract per snapshot (future + option strikes around ATM)
------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.McxTicks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.McxTicks
    (
        Id             bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_McxTicks PRIMARY KEY,
        TickTime       datetime2(0)  NOT NULL,          -- IST
        Symbol         nvarchar(60)  NOT NULL,          -- Groww trading symbol, e.g. CRUDEOIL16DEC268700CE
        Underlying     nvarchar(20)  NOT NULL,          -- CRUDEOIL / GOLD
        InstrumentType nvarchar(3)   NOT NULL,          -- FUT / CE / PE
        Strike         decimal(18,2) NULL,
        Expiry         date          NULL,
        Ltp            decimal(18,4) NOT NULL
    );
    CREATE INDEX IX_McxTicks_Symbol_TickTime     ON dbo.McxTicks (Symbol, TickTime);
    CREATE INDEX IX_McxTicks_Underlying_TickTime ON dbo.McxTicks (Underlying, TickTime) INCLUDE (Symbol, Ltp);
END
GO

------------------------------------------------------------------------------------------------
-- 2) McxQuotes : raw Groww quote payload (depth, OHLC, circuit limits...) for the future + ATM options
------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.McxQuotes', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.McxQuotes
    (
        Id         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_McxQuotes PRIMARY KEY,
        QuoteTime  datetime2(0)  NOT NULL,              -- IST
        Symbol     nvarchar(60)  NOT NULL,
        Underlying nvarchar(20)  NOT NULL,
        RawJson    nvarchar(max) NOT NULL               -- Groww "payload" object exactly as returned
    );
    CREATE INDEX IX_McxQuotes_Symbol_QuoteTime ON dbo.McxQuotes (Symbol, QuoteTime);
END
GO

------------------------------------------------------------------------------------------------
-- 3) McxCandles5m : 5-minute future candles (backfill ~55d + daily top-up), de-duplicated by PK
------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.McxCandles5m', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.McxCandles5m
    (
        Symbol        nvarchar(60)  NOT NULL,
        CandleTimeUtc datetime2(0)  NOT NULL,           -- UTC
        Underlying    nvarchar(20)  NOT NULL,
        [Open]        decimal(18,4) NOT NULL,
        High          decimal(18,4) NOT NULL,
        Low           decimal(18,4) NOT NULL,
        [Close]       decimal(18,4) NOT NULL,
        Volume        decimal(18,2) NOT NULL,
        CONSTRAINT PK_McxCandles5m PRIMARY KEY (Symbol, CandleTimeUtc)
    );
    CREATE INDEX IX_McxCandles5m_Underlying_Time ON dbo.McxCandles5m (Underlying, CandleTimeUtc);
END
GO

------------------------------------------------------------------------------------------------
-- VERIFY
------------------------------------------------------------------------------------------------
-- SELECT t.name, SUM(p.rows) AS [rows]
-- FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0,1)
-- WHERE t.name IN ('McxTicks','McxQuotes','McxCandles5m') GROUP BY t.name;
--
-- SELECT TOP 20 * FROM dbo.McxTicks ORDER BY Id DESC;
-- SELECT Underlying, MIN(CandleTimeUtc) AS FirstUtc, MAX(CandleTimeUtc) AS LastUtc, COUNT(*) AS Bars FROM dbo.McxCandles5m GROUP BY Underlying;

------------------------------------------------------------------------------------------------
-- ROLLBACK (destroys the recorded MCX data - only run if you want it gone)
------------------------------------------------------------------------------------------------
-- DROP TABLE IF EXISTS dbo.McxCandles5m;
-- DROP TABLE IF EXISTS dbo.McxQuotes;
-- DROP TABLE IF EXISTS dbo.McxTicks;
