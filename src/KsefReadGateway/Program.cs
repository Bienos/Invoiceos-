using InvoiceOS.KsefGateway;

// KSeF read gateway. Configuration: section "Gateway" (see GatewayHostOptions); secrets come from the environment.
if (args.Contains("--healthcheck"))
    return await GatewayHealthProbe.CheckAsync(GatewayHealthProbe.PortFrom(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")), TimeSpan.FromSeconds(5));

var app = GatewayApp.Build(GatewayKind.Read, args);
app.Run();
return 0;
