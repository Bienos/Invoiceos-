# 07 — Source register and decisions requiring validation

Checked public sources 8 Dec 2026. Documentation changes; pin exact official schema/API/SDK version before implementation. This pack is an engineering recommendation, not an audit or legal opinion.

| ID | Source | What it supports |
|---|---|---|
| S01 | https://github.com/CIRFMF/ksef-api | Official integration docs and libraries |
| S02 | https://github.com/CIRFMF/ksef-client-csharp | Official C# client, examples; check version/licence/feed |
| S03 | https://github.com/CIRFMF/ksef-api/blob/main/pobieranie-faktur/przyrostowe-pobieranie-faktur.md | Export package incremental sync and HWM |
| S04 | https://github.com/CIRFMF/ksef-api/blob/main/limity/limity-api.md | Rate limits, batch and synchronization guidance |
| S05 | https://ksef.podatki.gov.pl/informacje-ogolne-ksef-20/certyfikaty-ksef/ | Certificate purposes; MF statement about retaining tokens |
| S06 | https://github.com/CIRFMF/ksef-api/blob/main/api-changelog.md | Changes and effective rate-limit endpoint; version verification |
| S07 | https://code.claude.com/docs/en/settings ; https://code.claude.com/docs/en/permissions ; https://code.claude.com/docs/en/sandboxing ; https://code.claude.com/docs/en/hooks | Project/managed settings, permission/sandbox/hook boundaries; hosted behavior differs |
| S08 | https://code.claude.com/docs/en/best-practices | Compact instructions and scoped workflow |
| S09 | https://privacy.claude.com/en/articles/8956058-i-have-a-zero-data-retention-agreement-with-anthropic-what-products-does-it-apply-to ; https://privacy.claude.com/en/articles/10023548-how-long-do-you-store-my-data | Plan-dependent retention and ZDR eligibility; never assume ZDR |
| S10 | https://owasp.org/projects/asvs/ ; https://cheatsheetseries.owasp.org/cheatsheets/Multi_Tenant_Security_Cheat_Sheet.html | Application verification and tenant isolation |
| S11 | https://eur-lex.europa.eu/eli/reg/2016/679/oj?locale=PL ; https://csrc.nist.gov/pubs/sp/800/218/final | GDPR, secure development framework |
| S12 | https://www.saldeosmart.pl/cennik/biuro ; https://www.saldeosmart.pl/biuro | Saldeo capabilities, tiers/credits |
| S13 | https://scanye.pl/cennik/ ; https://scanye.pl/biura-rachunkowe | Scanye plans and office workflows |
| S14 | https://pomoc.symfonia.pl/data/fk/ERP/2027/data/dekretacja_z_ai.htm ; https://pomoc.symfonia.pl/data/fk/ERP/2026_4/data/zmiany_w_wersji.htm | Deterministic + AI steps, buffer, explanations and cloud data flow |
| S15 | https://taxxo.pl/sztuczna-inteligencja/ | Classification and payment matching |
| S16 | https://pomoc.comarch.pl/optima/pl/2026/dokumentacja/praca-rozproszona/ | Vendor XML exchange; verify fit and licensing |
| S17 | https://ktoryprogram.pl/programy/scanye-cennik-co-robi-czego-nie-robi/ | Secondary price snapshot, not official quote |
| S18 | https://www.gov.pl/web/kas/struktury-jpk-w-podatkach-dochodowych | JPK structures and varying applicability |
| S19 | https://www.postgresql.org/docs/current/ddl-rowsecurity.html | RLS behavior and bypass caveats |
| S20 | https://aws.amazon.com/fargate/pricing/ ; https://aws.amazon.com/about-aws/global-infrastructure/localzones/locations/ | Compute pricing factors and Warsaw Local Zone parent Frankfurt; no quote |

Open decisions: customer willingness to pay; real ERP export semantics/licences; exact MF TEST permissions, cert/HSM compatibility and rate limits; legal retention/role allocation and regulatory classification; cloud account region/service availability and vendor transfer terms; actual unit economics and benchmark; external audit and incident recovery; Claude Code hosted controls and account retention. No competitor product hands-on trial, financial statements review, representative user sentiment sample, .NET build, Docker run, cloud deployment, TEST call, penetration test or legal review was performed for this pack. Earlier conversation market estimates are not freshly validated.
