-- HeapCare.Site persistent enquiry and email delivery outbox schema (PostgreSQL)
CREATE TABLE IF NOT EXISTS site_enquiries (
    id uuid PRIMARY KEY,
    reference_number varchar(40) NOT NULL UNIQUE,
    kind integer NOT NULL, -- 1 = Demo, 2 = Contact
    full_name varchar(120) NOT NULL,
    email varchar(254) NOT NULL,
    organization_name varchar(160) NULL,
    phone_number varchar(32) NULL,
    designation varchar(120) NULL,
    areas_of_interest varchar(300) NULL,
    subject varchar(160) NOT NULL,
    message text NULL,
    privacy_consent_accepted boolean NOT NULL,
    created_at_utc timestamptz NOT NULL,
    idempotency_key varchar(128) NOT NULL UNIQUE
);

CREATE TABLE IF NOT EXISTS site_email_outbox (
    id uuid PRIMARY KEY,
    enquiry_id uuid NOT NULL REFERENCES site_enquiries(id) ON DELETE CASCADE,
    reference_number varchar(40) NOT NULL,
    message_kind integer NOT NULL, -- 1 = AdminNotification, 2 = VisitorAcknowledgement
    to_address varchar(254) NOT NULL,
    reply_to_address varchar(254) NULL,
    subject varchar(200) NOT NULL,
    html_body text NOT NULL,
    plain_text_body text NOT NULL,
    status integer NOT NULL, -- 1 = Pending, 2 = Sent, 3 = Failed, 4 = Processing
    attempt_count integer NOT NULL DEFAULT 0,
    next_attempt_utc timestamptz NOT NULL,
    last_error varchar(300) NULL,
    external_message_id varchar(128) NULL,
    sent_at_utc timestamptz NULL,
    lease_until_utc timestamptz NULL,
    claimed_by varchar(64) NULL,
    claim_token uuid NULL,
    UNIQUE (enquiry_id, message_kind)
);

ALTER TABLE site_email_outbox ADD COLUMN IF NOT EXISTS lease_until_utc timestamptz NULL;
ALTER TABLE site_email_outbox ADD COLUMN IF NOT EXISTS claimed_by varchar(64) NULL;
ALTER TABLE site_email_outbox ADD COLUMN IF NOT EXISTS claim_token uuid NULL;

CREATE INDEX IF NOT EXISTS ix_site_email_outbox_pending
    ON site_email_outbox (status, next_attempt_utc, lease_until_utc);
