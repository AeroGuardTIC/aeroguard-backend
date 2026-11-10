# AeroGuard Backend

This repository documents the planned ASP.NET Core Web API and SQL Server integration for AeroGuard. The system uses post-flight drone or RunCam imagery to identify potential mosquito breeding-risk sites for authorized PHI human verification and reporting. The product scope is mosquito breeding-risk detection.

## Planned responsibilities

- Serve the Angular frontend and enforce role and record access for Super Admin, SPHI, and PHI according to approved requirements.
- Coordinate mission, flight, imagery, and GPS evidence records.
- Send approved inference requests to the private Python FastAPI and YOLO11 service.
- Coordinate detection results, PHI review, audit history, and reporting.

Implementation follows the approved Master Prompt v0.8, API contracts, and subsequent decisions. This repository is at the documentation stage.

- [Backend architecture](docs/architecture.md)
- [SQL Server and FastAPI integration](docs/integration.md)
- [AeroGuard project documentation](https://github.com/AeroGuardTIC/aeroguard-project)
