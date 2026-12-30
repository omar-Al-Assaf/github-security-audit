CREATE TABLE github_api_cooldown (
    app_identity text NOT NULL,
    -- Installation IDs are positive. Zero represents the App credential used for token issuance.
    installation_id bigint NOT NULL CHECK (installation_id >= 0),
    retry_not_before timestamptz NOT NULL,
    PRIMARY KEY (app_identity, installation_id)
);
CREATE INDEX github_api_cooldown_expiry ON github_api_cooldown (app_identity, retry_not_before);
