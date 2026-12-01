using Pkbx.Agent.Service;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "PkbxAgent");
builder.Logging.AddEventLog(o => o.SourceName = "PkbxAgent");
builder.Logging.AddProvider(new FileLoggerProvider(builder.Configuration["Pkbx:LogDirectory"] ?? FileLoggerProvider.DefaultDirectory));

var options = builder.Configuration.GetSection("Pkbx").Get<AgentOptions>() ?? new AgentOptions();
builder.Services.AddSingleton(options);
builder.Services.AddHostedService<AgentWorker>();

var host = builder.Build();
host.Run();
