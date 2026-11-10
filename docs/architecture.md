# Backend architecture plan

Angular calls the ASP.NET Core API. The API enforces authentication, role and record access, and evidence visibility. It coordinates post-flight evidence uploads, inference, and review within approved workflows.

The backend manages approved metadata and workflow records in SQL Server. The approved evidence storage design governs where original imagery and derived artifacts live. GPS data stays linked to its source record. Detection results support PHI judgment, and reporting uses the review state allowed by the approved reporting rules.

The backend calls the private FastAPI service for inference. Angular reads results and sends review actions through ASP.NET Core. Keep service credentials and private service configuration server-side.

Confirm access rules, data ownership, evidence retention, and audit requirements against the approved Master Prompt v0.8 and decision register before implementation.
