using SystemWatch.Agent;

AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SystemWatch Agent";
});
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
