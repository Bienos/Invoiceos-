using InvoiceOS.KsefGateway;

// KSeF write gateway. Configuration: section "Gateway" (see GatewayHostOptions); secrets come from the environment.
var app = GatewayApp.Build(GatewayKind.Write, args);
app.Run();
