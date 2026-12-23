-- A grant made from a request for one host (deploy shop.loc -> staging) must not
-- approve the same action on another host. '*' = any host, as every grant made
-- before this column.
ALTER TABLE mcp_session_grants
    ADD COLUMN host_pattern TEXT NOT NULL DEFAULT '*';
