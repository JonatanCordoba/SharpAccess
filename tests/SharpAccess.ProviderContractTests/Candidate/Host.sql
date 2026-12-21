-- Synthetic deployment owner only. Install on a fresh, guarded test primary.
-- Supply owner, writer, reader and verifier as quoted role identifiers at provisioning.
-- Every locator pins one realm and scope. Realm, alias and tenant moves are unsupported.
-- No login inherits the owner. The runtime has no direct access to host data.
BEGIN;
CREATE SCHEMA sa_host AUTHORIZATION :owner;
SET LOCAL ROLE :owner;

CREATE TABLE sa_host.lifetime (
    locator bytea NOT NULL CHECK (octet_length(locator) BETWEEN 22 AND 293),
    incarnation uuid NOT NULL CHECK (incarnation <> '00000000-0000-0000-0000-000000000000'),
    PRIMARY KEY(locator, incarnation)
);

-- The anchor survives terminal deletion. Account-specific settings share one ordering point.
CREATE TABLE sa_host.anchor (
    locator bytea PRIMARY KEY,
    installation uuid NOT NULL,
    incarnation uuid NOT NULL,
    h bigint NOT NULL CHECK (h >= 0),
    hash text NOT NULL CHECK (octet_length(hash) BETWEEN 1 AND 2048),
    active boolean NOT NULL DEFAULT true,
    verified boolean NOT NULL DEFAULT true,
    deleted boolean NOT NULL DEFAULT false,
    policy boolean NOT NULL DEFAULT true,
    FOREIGN KEY(locator, incarnation) REFERENCES sa_host.lifetime(locator, incarnation)
);

-- One compare-and-advance path for the complete host writer set. Never trust a supplied next H.
-- Reuse requires a new lifetime after finality. An old hash must not authenticate a successor.
CREATE FUNCTION sa_host.change(i uuid, l bytea, expected bigint, action text, replacement text, successor uuid)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER VOLATILE SET search_path = pg_catalog, pg_temp AS $body$
DECLARE old_deleted boolean;
BEGIN
    SELECT deleted INTO old_deleted FROM sa_host.anchor
    WHERE installation = i AND locator = l AND h = expected AND h < 9223372036854775807 FOR NO KEY UPDATE;
    IF NOT FOUND OR action IS NULL OR action NOT IN
        ('credential','reset','rehash','disable','enable','unverify','verify','deny','allow','delete','reuse')
        OR (old_deleted <> (action = 'reuse')) THEN
        RETURN NULL;
    END IF;
    IF (action IN ('credential','rehash','reset','reuse')) <> (replacement IS NOT NULL)
        OR (action = 'reuse') <> (successor IS NOT NULL) THEN
        RETURN NULL;
    END IF;
    IF action = 'reuse' THEN
        INSERT INTO sa_host.lifetime VALUES(l, successor);
    END IF;
    UPDATE sa_host.anchor SET
        h = h + 1,
        hash = CASE WHEN action = 'delete' THEN '!' ELSE coalesce(replacement, hash) END,
        incarnation = coalesce(successor, incarnation),
        active = CASE WHEN action IN ('delete','disable','reuse') THEN false WHEN action = 'enable' THEN true ELSE active END,
        verified = CASE WHEN action IN ('delete','unverify','reuse') THEN false WHEN action = 'verify' THEN true ELSE verified END,
        deleted = action = 'delete',
        policy = CASE WHEN action IN ('deny','delete','reuse') THEN false WHEN action = 'allow' THEN true ELSE policy END
    WHERE locator = l;
    RETURN expected + 1;
END
$body$;

-- Host verifier reads a single eligible password observation before taking any long-lived lock.
CREATE FUNCTION sa_host.credential(i uuid, l bytea, lifetime uuid)
RETURNS TABLE(revision bigint, encoded text) LANGUAGE sql SECURITY DEFINER STABLE
SET search_path = pg_catalog, pg_temp AS $body$
    SELECT h, hash FROM sa_host.anchor WHERE locator = l AND installation = i AND incarnation = lifetime
        AND active AND verified AND NOT deleted AND policy
$body$;

-- Protect the committed host revision until the calling security transaction finishes.
CREATE FUNCTION sa_host.current_state(i uuid, l bytea)
RETURNS TABLE(lifetime uuid, revision bigint, eligible boolean, terminal boolean)
LANGUAGE sql SECURITY DEFINER VOLATILE SET search_path = pg_catalog, pg_temp AS $body$
    SELECT incarnation, h, active AND verified AND NOT deleted AND policy, deleted
    FROM sa_host.anchor WHERE locator = l AND installation = i FOR SHARE
$body$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA sa_host FROM PUBLIC;
GRANT USAGE ON SCHEMA sa_host TO :writer, :reader, :verifier;
GRANT EXECUTE ON FUNCTION sa_host.change(uuid,bytea,bigint,text,text,uuid) TO :writer;
GRANT EXECUTE ON FUNCTION sa_host.current_state(uuid,bytea) TO :reader;
GRANT EXECUTE ON FUNCTION sa_host.credential(uuid,bytea,uuid) TO :verifier;
COMMIT;
