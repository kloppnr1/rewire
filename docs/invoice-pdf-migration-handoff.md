# Handoff: invoice PDF migration to Settl

Updated 2026-11-30.

Context for continuing the Xellent→Settl invoice PDF migration at Verdo in a new session. Repos: NewSettlement.SettlInvoicePdfUpload, NewSettlement.DataMigration, NewSettlement.InvoicePdfIndex. Server: `APP-SERVER`, `C:\Services\DataMigration\`.

## Status (as of 2026-11-05)

- **Blob:** every migrated electricity customer in the state file has its invoice PDFs in Settl's blob storage (`hol/<account>/` + `manifest.json`): 51,618 customers and 982,686 PDFs, with none missing. Input state: `C:\Services\DataMigration\data\migration-state-20261104.json`.
- **This round (30 Oct–4 Nov):** 971 new customers and 41,922 new PDFs, on top of September's 50,647 customers.
- **Settl:** no answer yet, and the invoices are not yet available in Settl.
- **Ownership issues:** all 233 reviewed and saved in `C:\Services\DataMigration\data\handled-ownership-issues.csv`. generate-state-from-settl reads that list, and the last run showed 233 handled and 0 new.
- **Settlement check** (`--settlement-check`, max `EXU_LATESTBILLINGDATES.LATESTSTATEMENTDATE` must equal COS-1): 59,375 of 59,853 metering points settled. Afregning reviewed the rest and found nothing to bill.
- **Reports:** the Danish status, "Status fakturaer overført til Settl" (one page, Word), and the Afregning list, "Uafregnede målepunkter - Afregning.xlsx".

## How to rerun

Run on the server, in this order:

1. **Index new PDFs** (the PdfIndexService is stopped). From `C:\Services\DataMigration\PdfIndexCli`: `.\DataMigration.PdfIndexCli.exe index-pdfs --source <Lasernet PDF share>`
2. **Make a new state file.** From `C:\Services\DataMigration\OpsCli`: `.\DataMigration.OpsCli.exe generate-state-from-settl --env production --include-active --include-unknown-delivery-starts --skip-unresolved-source-accounts --settlement-check --output <new file>`
3. **Check nothing is dropped:** `.\DataMigration.OpsCli.exe compare-state <previous state> <new state> --output <new csv>`
4. **Dry-run the upload.** From `C:\Services\DataMigration\PdfExportCli`: `.\DataMigration.PdfExportCli.exe <new state> --reupload --dry-run`
5. **Upload for real:** the same command without `--dry-run`.

If PDFs are missing, request reprints with `request-missing --account <acc> --years 1`. Run it in PowerShell as administrator, and dry-run first, because it sends XML to production Lasernet.

## Open points

- [ ] Settl needs to make the invoices available in Settl. Waiting for their answer.
- [ ] Decide whether to start the PdfIndexService again or keep indexing by hand.
