# Sprint 16: Out-of-court settlement and gross vs axle overload split

Started 4 Dec 2026. Source: KURA review meeting of 15 Jul 2026 (actions 2 and 3), the settlement form KURA sent on 15 Jul and 23 Nov 2026, and Edwin's field report of 25 Nov 2026 (weighing screen showed Overload, ticket did not).

## Out-of-court settlement

| Item | Where |
|---|---|
| Entities `CaseSettlement` (one live per case and party) and `PersonSignature` (one per person) | `Models/Prosecution/` |
| Owner gender and nationality | `Models/Weighing/VehicleOwner.cs` |
| Flow: draft, party signed, confirmed; or scanned upload; void with reason | `Services/Implementations/Prosecution/SettlementService.cs` |
| Saved signatures in private blob storage, hard delete, per-document copies | `Services/Implementations/Prosecution/SignatureService.cs` |
| Endpoints `/api/v1/cases/{id}/settlements`, `/settlements/{id}/...`, `/signatures/...`, `/me/signature` | `Controllers/Prosecution/SettlementController.cs` |
| PDF (KURA layout, both signatures, Rule 41(2) table from `AxleFeeSchedules`) | `PdfDocuments/OutOfCourtSettlementDocument.cs` |
| Numbering type `out_of_court_settlement`, prefix OCS, yearly reset | `DocumentNumberService` |
| Invoice gate: at least one confirmed settlement when required | `InvoiceService.GenerateInvoiceAsync` |
| Per-organisation settings in `MetadataJson` (required before invoice, offence wording, repeat offender basis) | `Common/SettlementSettings.cs`, prosecution defaults endpoints |
| Permissions `prosecution.settlement.create`, `prosecution.settlement.confirm`, `signature.manage` | seeders and policy list |

## Gross vs axle overload split

| Item | Where |
|---|---|
| Stored `overload_type`, `axle_overload_kg`, `axle_groups_overloaded_count`; group totals on axles | `WeighingService` compliance step, `Common/OverloadTypes.cs` |
| Backfill of older weighings, hourly, bounded, every tenant database | `Services/BackgroundJobs/OverloadTypeBackfillJob.cs` |
| One filter and one aggregate for every count | `OverloadTypes.ApplyFilter`, `Common/WeighingStatsAggregate.cs` |
| Reporting mode per organisation (gross or split) | `OverloadReportingMode`, `/api/v1/settings/overload-reporting` |
| Daily stats view: gross, axle, axle only, both counts and kg sums | `Data/Migrations/Scripts/CreateMaterializedViews_20261204_OverloadSplit.sql` (dated copy: older migrations replay the original script, which must not use columns added later) |
| Ticket search: overload type plus six filters that were declared but never applied | `Common/WeighingSearchExtras.cs` |
| Weighing screen preview uses the shared engine before Take Weight | frontend `lib/weighing/previewCompliance.ts` |

## Fixed on the way

- View refresh job reached only the default database; KURA's dedicated database was refreshed only on restart. Background jobs now run per database (`Services/Infrastructure/TenantDatabaseScopes.cs`).
- Process-wide caches keyed without the database (Act configuration, settings, integration credentials including eCitizen, case status ids, exchange rates, two dashboard caches). Keys now carry the database (`Common/DatabaseCacheScope.cs`) and, for dashboards, the tenant.
- EAC Act code passed where the framework was expected on the ticket read path.
- Reports grouped days by UTC date; station performance used UTC dates and loaded every row.
- Axle violations and the axle overload report loaded every row or every id into memory.

## Open

- Owner signatures need the owner present at the station or a signed paper copy.
- Check the KURA tenant's overload reporting mode after deploy (expected gross).
