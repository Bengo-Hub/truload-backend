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

## Monitoring and evidence for the contract KPIs

| Item | Where |
|---|---|
| Server decision time stored on every weighing (`decision_ms`) for the under one second KPI | `WeighingService.CalculateComplianceAsync` |
| Availability heartbeat every five minutes on each database (`service_heartbeats`, 400 days kept) | `Services/BackgroundJobs/HeartbeatJob.cs` |
| Fresh databases can replay every migration: the shared view script runs in a savepoint and is skipped when it needs a column a later migration adds; new view changes use dated script copies | `Data/Migrations/MigrationScriptHelper.cs` |
| Restore test of the KuraWeigh nightly backup, 4 Dec 2026: restored in 8 seconds, row counts matched live | maintenance register in the support report |

Monthly availability: share of five minute slots in the month with a `service_heartbeats` row. Monthly decision time: median and 95th percentile of `decision_ms` for finished weighings.

## Follow up, 13 Dec 2026

| Item | Where |
|---|---|
| Settlement permissions seeded on live (seeding v35); officers sign in again to receive them. Before this only the paper upload was reachable. | `Program.cs` |
| Driver who is also the owner: one settlement covers both offences; owner settlement refused when covered. Owner stays optional; one confirmed settlement from either releases the invoice. | `SettlementService`, `OutOfCourtSettlementDocument` |
| Users working at several stations: `user_stations`, middleware access check (primary, assigned, or HQ/Superuser/System Admin), `GET stations/my-stations`, `my-station` follows `X-Station-ID`, user create/update `additionalStationIds` | `Middleware/TenantContext.cs`, `StationsController`, `UsersController` |
| Frontend: working station switcher in the top bar, HQ pick-a-station card on the weighing screens, additional stations on the user form, settlement owner-absent and driver-is-owner UI | truload-frontend |
| Dedicated databases seed only their own organisation and the platform organisation | `UserManagementSeeder` |
| In-session `select-station` retired. A station picked at sign-in (local or SSO) becomes the working station (`workingStationId` in the login response) and no longer rebinds the primary station; only users with no primary station still get one bound. | `AuthController`, `lib/auth/api.ts` |
| Station switcher redesigned: searchable dialog (bottom sheet on phones) grouped into reports, primary and other stations, with keyboard navigation, so long station lists stay usable | `WorkingStationSwitcher.tsx` |

## Follow-up, 14 December 2026

| Item | Where |
|---|---|
| Compliance rate basis: GVW (axle warnings count as compliant), axle, GVW and axle, or legal only. Default GVW for Traffic Act tenants (KURA) and GVW and axle for EAC tenants. The statistics response returns every basis; the tickets page has a switch, the dashboard names the basis, reports take a `complianceBasis` filter and print it beside the rate. Station performance and the four weighing reports use the same helper. | `Common/OverloadTypes.cs` (`ComplianceBasis`), `WeighingController`, `StationsController`, `WeighingReportGenerator`, `TicketsStatsBar` |
| The responsible officer's saved signature prints on the weight ticket, prohibition order, load correction memo, charge sheet, invoice and receipt. Invoices follow the prosecution officer, or the weighing officer for commercial invoices. Officers without a signature are asked once after sign-in. | `QuestPdfService`, `BaseDocument.WithSigner`, `SignatureService.ResolveUserSignerAsync`, `SignatureRequestPrompt` |
| Audit log retention: tenant setting (default 365 days, 0 keeps forever, 30 to 3650 accepted). A nightly job saves entries past retention as a gzip CSV in private storage, records the archive, deletes the entries in the same transaction, and emails tenant admins a link to the security settings, where archives are listed and downloaded. Bounded to 50,000 entries per organisation per run, retried twice, one run at a time. | `AuditLogRetentionJob`, `Common/AuditRetention.cs`, `AuditLogController`, `audit_log_exports`, `AuditRetentionCard` |

Before this, audit entries were never removed: a purge method existed but nothing called it, and nothing was emailed.

Field fix, 14 Dec (17f21a8): after the working station switcher went live, HQ and System Admin users were limited to their working station by the global query filter. Charge calculation returned 404 for weighings from other stations, so the Create Prosecution Case button never showed. Permissions were correct all along. HQ, Superuser and System Admin users now see every station again; the working station only decides where new records are saved. Confirmed on the test site: a System Admin opened a prosecution four minutes after the deploy and three more on 15 Dec.

## Open

- Shared user signatures: auth-api owns them (deployed 14 Dec), shared-ui-lib v0.1.166 holds the pad, auth-client v0.21.0 the Go client. TruLoad now reads and saves SSO officers' signatures through auth-api (linked on their next SSO sign-in) and keeps its own store for KURA local accounts, drivers and owners. ERP, Inventory and Projects approvals are live (15 Dec); Treasury is in progress. No officer has signed in through SSO since the TruLoad release, so the shared path is still to be confirmed in use.
- Decided 14 Dec: approvals keep a fixed copy of the signature (settlements already do). Weight tickets, invoices and receipts print the officer's current signature when rendered.
- KURA `app_base_url` is set (14 Dec), so archive emails link to its own site.

- KURA (default Act TRAFFIC_ACT on kuraweigh) runs in gross reporting mode with the settlement required before invoices, both by default.
- zod is on major version 3; its advisory is fixed only in version 4, which is a separate upgrade.
