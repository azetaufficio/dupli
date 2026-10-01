-- Optional features each agent build reports in its heartbeat (e.g. 'restore.location', needed for a cross-agent
-- restore). Agents that predate the field simply keep the empty default until they report.
--
-- The new agent status 'Archived' needs no change here: agent.status is plain text (the enum name), with no
-- CHECK constraint.

ALTER TABLE agent ADD COLUMN capabilities text[] NOT NULL DEFAULT '{}';
