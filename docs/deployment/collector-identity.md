# Collector identities, secrets and Linux operation

The Linux collector runs the same hosted workers and PostgreSQL lease/claim code as the Windows service. The effective Unix UID is encoded as a Unix user SID, `S-1-22-1-<uid>`, for capability-discovery audit records. It conveys no dashboard or target authorization. Each collector process still has a fresh execution GUID. All replicas must use the same repository, identity fingerprint key, protected content keys and configuration. Multiple replicas share due work. Lease expiry, repository-clock checks and fencing govern recovery after process loss.

Compose monitors a local readiness file. When `SqlObserver:Collector:HealthFile` is configured, the worker probes the repository compatibility port every ten seconds, updates the file on success, and removes it on failure or shutdown. Check its modification time as well as its existence. The probe exercises repository connectivity. Use the dashboard's collection timestamps and lease/error counters to diagnose individual SQL targets. An unhealthy container requires operator/host monitoring. Docker restart policies act on process exit.

## Integrated SQL connections

Windows services retain their existing SSPI/gMSA path, DPAPI key handling and provisioned Event Log alert destination. Linux SqlClient can use a Kerberos ticket cache. Supply a stable FQDN and TCP port, correct forward/reverse DNS, an MSSQLSvc SPN on the SQL service account, synchronized clocks, KDC reachability, a trusted SQL certificate and GSSAPI/Kerberos libraries. Mount krb5.conf read-only and a ticket cache readable by the non-root app UID. Set `KRB5CCNAME` to that cache. The identity managing the cache must acquire and renew tickets before expiration. Validate `CONNECTIONPROPERTY('auth_scheme')` as KERBEROS using a real service principal. This change has no live KDC qualification evidence. Linux PDH, WMI/CIM, Event Log provisioning and host CPU-pair sampling do not have substitute readers. Use Windows collector replicas for deployments that require those host operations. The shared work queue has no OS-affinity routing, so a mixed Windows/Linux pool can assign host work to a Linux replica. Configure HTTPS webhook destinations for Linux alert delivery.

## Explicit alternate SQL identities

`SqlObserver:SqlServerAuthenticationProfiles` is a host-admin-managed configuration array. Put matching non-secret entries in Server and Collector configuration on every replica so the reported mode matches the actual collector identity. Obtain the target GUID from target administration. Use one entry per target. A target without an entry uses integrated authentication. A configured entry with a mismatched endpoint or certificate name fails before login.

```json
{
  "SqlObserver": {
    "SqlServerAuthenticationProfiles": [
      {
        "TargetId": "<target-guid>",
        "Host": "sql01.example.net",
        "TcpPort": 1433,
        "Mode": "SqlPassword",
        "UserId": "observer"
      }
    ]
  }
}
```

For `SqlPassword`, mount a directly readable UTF-8 password file at `/run/secrets/sqlobserver-targets/<lowercase-target-guid>.password` **in the Linux collector only**. Use 1–128 characters with no NUL or line ending. Set mode 0400 or 0440 and restrict ownership to the service UID or a dedicated secret-reader group. Protect the enclosing directory and its parent mounts from untrusted writers. `SQLOBSERVER_TARGET_SECRET_DIRECTORY` overrides the directory. A Docker secret, or a read-only file materialized by an external secret provider, can back the file. For rotation, replace the mounted file and restart the replicas when a file bind mount pins the previous inode. The collector passes the password separately as SqlCredential and disables pooling on this path.

For Azure SQL set `Mode` to `EntraManagedIdentity` or `EntraWorkloadIdentity`. Use the public-cloud logical SQL server DNS name ending in `.database.windows.net`, including with private DNS. Assign the monitoring identity to the **collector** host, and provision its least-privilege database login/user. For system-assigned MI omit `UserId`. For a user-assigned MI set it to the client ID. For a federated workload set `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` and `AZURE_FEDERATED_TOKEN_FILE` as required by the SqlClient Azure provider. The gateway identity needs no SQL grants. Certificate validation is mandatory for every alternate mode.

Register the target through the existing admin page or API. In Server settings, copy Server ID into the binding. Reload Server settings after updating the configuration and check Collector authentication. Deploy the configuration on all replicas and request rediscovery. After migration 0382, discovery contract 5 checks the observed login scheme (SQL or FEDAUTH), encrypted TCP, engine edition/major, Windows platform, non-sysadmin status and the applicable VIEW SERVER STATE or VIEW SERVER PERFORMANCE STATE grant. An admitted target enters the existing scheduled live activity worker. Its versioned alternate-login contract rechecks the actual capture session before running the fixed activity query under the original lease, cadence, row bounds and cancellation deadline. A changed endpoint, missing privilege or newly elevated login prevents capture.

The scheduled activity contract covers SQL Server on Windows majors 13–17, Standard, Enterprise and Express editions, plus Azure SQL Managed Instance when it supplies the required evidence. Azure SQL Database major 12 and other editions remain outside this sampler. Other Windows-integrated collectors retain their own manifest requirements, including when configuration changes leave a cached usable profile. Live target and engine qualification is pending. The HTTP registration form accepts addresses and target labels; only operator configuration selects alternate authentication and can point a target at a collector-owned secret.

## Protected query, plan and alert content

On Linux use `SqlObserver:LiveActivity:MountedKeyPath` and `SqlObserver:QueryContent:MountedKeyPath` with **separate**, random 32-byte binary files. Give the collector and server read-only access. Both processes must receive the same file for each purpose. SQL text, plan data and live query text retain their existing authenticated encryption and response authorization. Use `AlertDestinations:<reference>:Signing:MountedKeyPath` with an independent HMAC signing key and the existing KeyId for a signed webhook. Use a protected, trusted directory and 0400 or 0440 files. A missing mounted file or invalid mode is a configuration error. The Windows ProtectedKeyPath remains machine-DPAPI protected and subject to ACL checks.

Back up the content keys, fingerprint key and signing material separately from PostgreSQL, encrypted and under operator access control. Restore the exact originals before recreating services. Generating a replacement key changes the identifier and prevents decryption of existing content. Rotate only after protected records have expired or a separately verified re-encryption procedure is available. Preserve the old Windows machine keys for legacy DPAPI recovery. Moving to Linux with retained protected records requires an approved offline transfer of the original unwrapped application keys to the Linux secret store. There is no automatic cross-machine DPAPI export.

## Qualify a real target login

Run the following separately for each credential mode and engine in the authorized environment. Set `SQLOBSERVER_TARGET_QUALIFICATION_FILE` to an absolute path to a JSON file containing **one** configuration object with the TargetId, Host, TcpPort, Mode and optional UserId described above. Use `WindowsIntegrated` to test a Kerberos login. Place secrets and CA roots exactly as in the deployment. The test opens the product connection and checks the negotiated authentication scheme and the sysadmin flag. For alternate credentials, it also runs one bounded live capture with text disabled and checks the row limit. Run the normal collector catalog and validate actual readings and target permissions separately.

```sh
dotnet test tests/SqlObserver.IntegrationTests.SqlServer --filter Category=RequiresTargetAuthenticationQualification
```

Selecting this test without the qualification file fails its lab precondition. Treat a provider that cannot return positive non-sysadmin evidence as unqualified.
