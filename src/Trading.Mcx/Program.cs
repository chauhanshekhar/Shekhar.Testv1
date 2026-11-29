using Trading.Mcx;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.Configure<McxSettings>(builder.Configuration.GetSection("Mcx"));
builder.Services.AddSingleton<GrowwMcxClient>();
builder.Services.AddSingleton<McxInstrumentCatalog>();
builder.Services.AddSingleton<McxDbSink>();
builder.Services.AddHostedService<McxRecorderWorker>();
builder.Services.AddHostedService<McxPaperWorker>();
builder.Build().Run();
