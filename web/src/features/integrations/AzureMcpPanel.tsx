import { useEffect, useRef, useState } from "react";
import { apiFetch } from "../../apiClient.ts";

interface Status {
  configured: boolean;
  deploymentAllows: boolean;
  admission: { enabled: boolean; revision: number } | null;
  gatewayEndpoint: string | null;
  connectivity: string | null;
  health: string;
  lastSuccessfulProbe: string | null;
  lastSuccessfulRequest: string | null;
  gatewayVersion: string | null;
  certificateExpires: string | null;
  verifiedRequests: number;
  failedRequests: number;
}

export function AzureMcpPanel() {
  const [status, setStatus] = useState<Status>();
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), []);

  async function read(test: boolean) {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    setMessage("");
    try {
      const response = await apiFetch("/api/v1/integrations/azure-mcp" + (test ? "/test" : ""), {
        method: test ? "POST" : "GET", cache: "no-store", signal: controller.signal,
      });
      if (!response.ok) throw new Error();
      const data: Status = await response.json();
      if (!controller.signal.aborted) setStatus(data);
    } catch {
      if (!controller.signal.aborted) {
        setStatus(undefined);
        setMessage("Gateway diagnostics could not be loaded.");
      }
    } finally { if (!controller.signal.aborted) setBusy(false); }
  }
  async function setAdmission() {
    if (!status?.admission || busy) return;
    const controller = new AbortController();
    pending.current = controller;
    setBusy(true);
    setMessage("");
    try {
      const response = await apiFetch("/api/v1/integrations/azure-mcp/admission", {
        method: "PUT", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ enabled: !status.admission.enabled, expectedRevision: status.admission.revision }),
        signal: controller.signal,
      });
      if (response.status === 409) {
        await read(false);
        setMessage("Another administrator changed gateway access. Review the current setting.");
      } else if (response.ok) {
        await read(false);
      } else {
        setMessage("Gateway access could not be changed. Refresh the status before retrying.");
      }
    } catch {
      if (!controller.signal.aborted) setMessage("Gateway access could not be confirmed. Refresh the status before retrying.");
    } finally {
      if (!controller.signal.aborted) setBusy(false);
    }
  }

  return <details className="panel" onToggle={event => {
    if (event.currentTarget.open) void read(false);
    else pending.current?.abort();
  }}>
    <summary>Azure MCP integration</summary>
    {message && <p role="alert">{message}</p>}
    {busy && <p role="status">Checking gateway status…</p>}
    {status && <>
      <p>Remote MCP access: {status.deploymentAllows ? (status.admission?.enabled ? "Enabled" : "Disabled") : "Disabled by deployment policy"}</p>
      {status.deploymentAllows && status.admission && <button type="button" disabled={busy} onClick={() => void setAdmission()}>
        {status.admission.enabled ? "Disable remote MCP access" : "Enable remote MCP access"}
      </button>}
      <p>{status.configured ? status.gatewayEndpoint : "Gateway diagnostics are disabled in the server configuration."}</p>
      {status.configured && <><dl>
        <dt>Connectivity</dt><dd>{status.connectivity}</dd>
        <dt>Readiness at last check</dt><dd>{status.health}</dd>
        <dt>Last successful connection test</dt><dd>{status.lastSuccessfulProbe ?? "No successful test"}</dd>
        <dt>Gateway TLS certificate expires</dt><dd>{status.certificateExpires ?? "Unknown until TLS connects"}</dd>
        <dt>Gateway version</dt><dd>{status.gatewayVersion ?? "Unknown"}</dd>
        <dt>Gateway authentication</dt><dd>{status.verifiedRequests ? "Verified traffic observed" : "Awaiting verified traffic"}</dd>
        <dt>Last successful MCP request</dt><dd>{status.lastSuccessfulRequest ?? "No successful request"}</dd>
        <dt>Verified requests since server startup</dt><dd>{status.verifiedRequests}</dd>
        <dt>Failed requests among verified requests</dt><dd>{status.failedRequests}</dd>
      </dl><button type="button" disabled={busy} onClick={() => void read(true)}>Test gateway connection</button></>}
    </>}
  </details>;
}
