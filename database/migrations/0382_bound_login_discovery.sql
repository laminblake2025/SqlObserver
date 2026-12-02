-- Distinguish the credential-bound live activity contract from integrated-only discovery evidence.
SET LOCAL ROLE sqlobserver_migrator;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '5min';

ALTER TABLE control.capability_discovery_attempt
    DROP CONSTRAINT ck_capability_attempt_auth_scheme,
    DROP CONSTRAINT ck_capability_attempt_security_evidence,
    ADD CONSTRAINT ck_capability_attempt_auth_scheme CHECK
        (authentication_scheme IN ('kerberos','ntlm','sql_authentication','unknown') OR
         (collector_id='capability.connection' AND collector_manifest_version=5 AND output_schema_version=5 AND authentication_scheme='federated')),
    ADD CONSTRAINT ck_capability_attempt_security_evidence CHECK (
      (collector_id='capability.connection' AND collector_manifest_version=5 AND output_schema_version=5 AND (
          (outcome IN ('supported','degraded','unsupported') AND authentication_scheme IN ('sql_authentication','federated')
              AND transport_encrypted AND NOT is_sysadmin AND discovery_reason <> 'authentication_scheme_fallback')
          OR (outcome='security_policy_rejected' AND (
              (discovery_reason='excessive_privilege' AND is_sysadmin) OR
              (discovery_reason='transport_not_encrypted' AND NOT transport_encrypted) OR
              discovery_reason='authentication_scheme_mismatch'))
      ))
      OR (
        (
            outcome = 'supported'
            AND authentication_scheme = 'kerberos'
            AND transport_encrypted
            AND NOT is_sysadmin
        )
        OR
        (
            outcome = 'degraded'
            AND authentication_scheme IN ('kerberos', 'ntlm')
            AND transport_encrypted
            AND NOT is_sysadmin
            AND
            (
                (authentication_scheme = 'ntlm' AND discovery_reason = 'authentication_scheme_fallback')
                OR
                (authentication_scheme = 'kerberos' AND discovery_reason <> 'authentication_scheme_fallback')
            )
        )
        OR
        (
            outcome = 'unsupported'
            AND authentication_scheme IN ('kerberos', 'ntlm')
            AND transport_encrypted
            AND NOT is_sysadmin
        )
        OR
        (
            outcome = 'security_policy_rejected'
            AND
            (
                (discovery_reason = 'excessive_privilege' AND is_sysadmin)
                OR (discovery_reason = 'transport_not_encrypted' AND NOT transport_encrypted)
                OR
                (
                    discovery_reason = 'authentication_scheme_mismatch'
                    AND authentication_scheme NOT IN ('kerberos', 'ntlm')
                )
            )
        )
        OR
        (
            outcome NOT IN ('supported', 'degraded', 'unsupported', 'security_policy_rejected')
            AND authentication_scheme = 'unknown'
            AND NOT transport_encrypted
            AND NOT is_sysadmin
        )
        OR
        (
            outcome = 'pending'
            AND authentication_scheme = 'unknown'
            AND NOT transport_encrypted
            AND NOT is_sysadmin
        )
      )
    ) NOT VALID;
ALTER TABLE control.capability_discovery_attempt VALIDATE CONSTRAINT ck_capability_attempt_security_evidence;
