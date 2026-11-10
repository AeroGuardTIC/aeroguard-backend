# Backend integration plan

## SQL Server

Confirm approved entities, relationships, lifecycle states, and migration ownership before designing the schema. Use approved configuration and secret storage for connection credentials. Use synthetic data in development examples and verify migration changes separately before applying them to a shared database.

## Private FastAPI and YOLO11

ASP.NET Core will submit authorized inference inputs and consume results according to the approved contract. Confirm how imagery is referenced or transferred, how GPS provenance is represented, how the model version is identified, and how failures, timeouts, and retries are handled. Decide how to correlate inference results to evidence and avoid duplicate processing before implementing job orchestration.

## Angular and PHI review

Expose only evidence and actions allowed for the authenticated user. Keep AI output and the authorized human decision traceable as separate records or fields according to the approved contract. Confirm reporting rules and error responses with frontend and AI owners.

Use [project documentation](https://github.com/AeroGuardTIC/aeroguard-project) for approved contract and decision records. This plan leaves endpoint names, payloads, and database schema to those records.
