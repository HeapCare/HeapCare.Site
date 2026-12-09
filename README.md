# HeapCare Site

> **HeapCare migration status:** The public Site project/solution paths, assembly name, namespaces, UI styles, metadata, logo and container build have been migrated and merged to main. The GitHub repository slug is HeapCare.Site. The public contact page does not publish a support email until an official HeapCare address is configured.

Public-facing HeapCare product and engineering information website.

This is separate from the authenticated hospital workspace in HeapCare.Web. It describes the hospital platform vision, implemented foundations, planned modules, architecture and repository-derived technology stack. Capabilities are labelled by delivery status; planned features are not represented as released functionality.

## Technology

- .NET 8 / ASP.NET Core
- Blazor Server and Razor components
- MudBlazor 8.14.0
- Bootstrap 5.3.3 (public host stylesheet)
- Custom responsive CSS design system

## Public information architecture

- `/` — platform overview, product principles and architecture summary.
- `/features` — complete hospital module catalogue with implementation/planned status labels.
- `/demo` — product walkthrough information; a standard self-service demo environment is not currently published.
- `/clinical-workflow` — public, illustrative doctor and care-team journey with diagrams and clear current/planned status labels.
- `/hospital-journeys` — role-based journeys for organization administration, reception, patient/guardian, doctor, nursing, pharmacy, diagnostics, IPD, billing and follow-up; each section separates existing foundations from planned or gated capabilities.
- `/technology` — technologies, frameworks, libraries, infrastructure, DevOps, observability and test tooling used across the HeapCare repositories.
- `/about` — product vision and engineering principles.
- `/contact` — product and technical inquiry information.

## Run locally

Requires the .NET 8 SDK.

Restore and run `src/HeapCare.Site/HeapCare.Site.csproj` with `dotnet restore` and `dotnet run --project src/HeapCare.Site/HeapCare.Site.csproj`.

The public site is informational; it does not authenticate hospital users or expose patient data. The authenticated workspace is deployed and configured separately.

Clinical and hospital journey pages are high-level product explanations. They identify current foundations separately from future-state workflows. Detailed role permissions, credential-review decisions and internal security controls remain in the product/engineering workflow documentation. The public page explicitly distinguishes the current ClinicalUser OPD note foundation from planned doctor-profile verification, prescribing and pharmacy/diagnostic fulfilment.

## Container deployment

A multi-stage Dockerfile publishes the .NET 8 application into the ASP.NET Core runtime image, runs as the non-root `app` user and listens on port 8080. The `/health` endpoint provides a basic process-level HTTP health probe.

Build and run locally:

- `docker build -t heapcare-site .`
- `docker run --rm -p 8080:8080 heapcare-site`
- Open `http://localhost:8080`

The container is provider-neutral. Configure the chosen hosting provider, HTTPS termination, custom domain, WebSocket support for Blazor Server, health check path `/health`, secrets/configuration and deployment policy in that provider. No provider-specific deployment is assumed by this repository.

## Validation

The GitHub Actions workflow restores and builds the .NET 8 website, builds the deployment container, checks the health payload and smoke-tests every public information route on pull requests.
