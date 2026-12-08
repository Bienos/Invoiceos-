using InvoiceOS.KsefGateway;

// KSeF read gateway. Configuration: section "Gateway" (see GatewayHostOptions); secrets come from the environment.
var app = GatewayApp.Build(GatewayKind.Read, args);
app.Run();
