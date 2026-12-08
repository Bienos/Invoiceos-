# Official sample fixtures
`invoice-template-fa-3.xml` is copied from the official MF SDK repository
(CIRFMF/ksef-client-csharp @ d4d9dc43, `KSeF.Client.Tests.Core/Templates/invoice-template-fa-3.xml`, MIT licence)
with placeholders `#nip#` → `1111111111` (the SDK's own synthetic buyer value) and `#invoice_number#` → `0001`.
It contains synthetic test data only. Used to verify the parser and embedded XSD against an MF-authored document.
