-- ============================================================================
-- Migration 025 — intent_subject: bind an approval to exactly what it approves
--
-- Domain and host do not identify every operation: a rollback approved for a
-- site could be spent on any of its hosts, a restore on any snapshot, a DNS
-- approval on any record of the zone and a SQL approval on any statement.
-- `subject` holds the deploy, snapshot, record or SQL text the approval is
-- for (covered by the signature); `subject_label` is the daemon's description
-- of it, shown to the operator.
--
-- Additive — DEFAULT NULL keeps existing rows valid without backfill.
-- ============================================================================

ALTER TABLE deploy_intents
    ADD COLUMN subject TEXT;

ALTER TABLE deploy_intents
    ADD COLUMN subject_label TEXT;
