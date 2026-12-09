using InvoiceOS.KsefGateway;

// KSeF write gateway. Configuration: section "Gateway" (see GatewayHostOptions); secrets come from the environment.
if (args.Contains("--healthcheck"))
    return await GatewayHealthProbe.CheckAsync(GatewayHealthProbe.PortFrom(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")), TimeSpan.FromSeconds(5));

var app = GatewayApp.Build(GatewayKind.Write, args);
app.Run();
return 0;
