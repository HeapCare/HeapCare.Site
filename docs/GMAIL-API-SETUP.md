# HeapCare.Site — Gmail API Setup Guide

`HeapCare.Site` sends `/demo` and `/contact` emails **exclusively over HTTPS** using the Google Gmail API (`users.messages.send`). Render Free blocks outbound SMTP ports (25, 465, 587), so **SMTP and Gmail App Passwords are NOT used**.

- **Sender address:** `heapcare@gmail.com`
- **Admin recipient:** `heapcare@gmail.com`
- **Required OAuth scope (narrowest):** `https://www.googleapis.com/auth/gmail.send`

> **Never commit** OAuth client JSON files, client secrets, refresh tokens, or `.env` files to Git.

---

## 1. Create or select a Google Cloud project
1. Open [Google Cloud Console](https://console.cloud.google.com/) signed in as the account owner.
2. Create a new project (e.g., `heapcare-site-mail`) or select an existing project.

## 2. Enable the Gmail API
1. Navigate to **APIs & Services → Library**.
2. Search for **Gmail API** and click **Enable**.

## 3. Configure the OAuth consent screen
1. Navigate to **APIs & Services → OAuth consent screen**.
2. Choose **External** (required for a personal `@gmail.com` account).
3. Fill in:
   - App name: `HeapCare Website Mailer`
   - User support email: `heapcare@gmail.com`
   - Developer contact email: `heapcare@gmail.com`
4. Add **only** the narrow scope: `https://www.googleapis.com/auth/gmail.send`.
5. Under **Test users**, add `heapcare@gmail.com`.

> **Important OAuth Publishing Warning:** An **External** OAuth app left in **Testing** status causes refresh tokens for sensitive scopes (including `gmail.send`) to **expire after 7 days**. Do **not** consider Gmail API delivery production-ready until you address Google OAuth publishing/verification for long-term refresh tokens.

## 4. Create OAuth 2.0 client credentials
1. Go to **APIs & Services → Credentials → Create Credentials → OAuth client ID**.
2. Application type: **Web application** (or Desktop app for local token generation).
3. If using Web application with OAuth 2.0 Playground, add redirect URI:
   `https://developers.google.com/oauthplayground`
4. Copy the generated **Client ID** and **Client Secret** directly into your password manager (do not commit the JSON download).

## 5. Generate an offline refresh token for `heapcare@gmail.com`
1. Open [OAuth 2.0 Playground](https://developers.google.com/oauthplayground/).
2. Click the gear icon → check **Use your own OAuth credentials** → paste your Client ID and Client Secret.
3. In Step 1, enter scope: `https://www.googleapis.com/auth/gmail.send` → click **Authorize APIs**.
4. Sign in as **`heapcare@gmail.com`** and grant permission.
5. In Step 2, click **Exchange authorization code for tokens**.
6. Copy the **`refresh_token`** directly into your secret store. *(Do NOT use your Gmail App Password — that only works with SMTP.)*

## 6. Configure Render environment variables
In your Render Free Web Service → **Environment**, set:

```text
Gmail__Enabled=true
Gmail__ClientId=<your-oauth-client-id>
Gmail__ClientSecret=<your-oauth-client-secret>
Gmail__RefreshToken=<your-offline-refresh-token>
Gmail__SenderAddress=heapcare@gmail.com
Gmail__AdminRecipient=heapcare@gmail.com
EnquiryStorage__ConnectionString=<your-postgres-connection-string>
# (or set Render's standard DATABASE_URL)
Turnstile__Enabled=true
Turnstile__SiteKey=<your-cloudflare-turnstile-site-key>
Turnstile__SecretKey=<your-cloudflare-turnstile-secret-key>
```

Initialize the database tables using `docs/sql/001_site_enquiries.sql` (also auto-created idempotently when `EnquiryStorage__AutoInitializeSchema=true`).

## 7. Local configuration (never committed)
Use `dotnet user-secrets` inside `src/HeapCare.Site` or an untracked `.env` file:

```bash
dotnet user-secrets init --project src/HeapCare.Site
dotnet user-secrets set "Gmail:Enabled" "true" --project src/HeapCare.Site
dotnet user-secrets set "Gmail:ClientId" "<client-id>" --project src/HeapCare.Site
dotnet user-secrets set "Gmail:ClientSecret" "<client-secret>" --project src/HeapCare.Site
dotnet user-secrets set "Gmail:RefreshToken" "<refresh-token>" --project src/HeapCare.Site
```

## 8. Verify live email delivery
1. Deploy/start with the environment variables above.
2. Submit one controlled test enquiry on `/demo` and one on `/contact` using an address you control.
3. Confirm both admin notifications arrive at `heapcare@gmail.com` with visitor `Reply-To`.
4. Confirm visitor acknowledgement emails arrive without claiming a meeting is booked.
5. Confirm rows persist in `site_enquiries` and `site_email_outbox` with `status = 2` (`Sent`).

## 9. Revoke and rotate credentials
1. Revoke access at `https://myaccount.google.com/permissions` (remove `HeapCare Website Mailer`).
2. Delete/rotate the OAuth client secret in Google Cloud Console.
3. Generate a new refresh token using Step 5 and update Render environment variables.
