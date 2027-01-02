import { useEffect, useState } from "react";
import { useApi } from "@younics/sunder-sdk/react";
import { Self } from "#sunder/api";
import { id as packageId, name as packageName } from "../../sunder.package.json";
import { greetingName } from "./name.mjs";

const defaultName = "Sunder App";
const pending = { kind: "loading", message: "Waiting for the Worker…" };

export function App() {
  const api = useApi(Self);
  const [name, setName] = useState("");
  const [request, setRequest] = useState({ name: defaultName });
  const [status, setStatus] = useState(pending);
  const busy = status.kind === "loading";

  useEffect(() => {
    const cancellation = new AbortController();
    const signal = cancellation.signal;
    void api.greetings.greet(request, { signal }).then(
      message => { if (!signal.aborted) setStatus({ kind: "ready", message }); },
      () => {
        if (!signal.aborted) setStatus({
          kind: "error", message: "Couldn’t reach the Worker. Check package permissions and try again.",
        });
      },
    );
    return () => cancellation.abort();
  }, [api, request]);

  function send() {
    if (busy) return;
    const recipient = greetingName(name);
    if (recipient === null) {
      setStatus({ kind: "error", message: "Enter a name of up to 256 characters." });
      return;
    }
    setStatus(pending);
    setRequest({ name: recipient });
  }

  return (
    <main className="shell">
      <div className="content">
        <header>
          <div className="eyebrow">
            <svg width="28" height="28" viewBox="0 0 28 28" aria-hidden="true">
              <path d="M4 9 14 5 24 9 14 13Z M4 9 1.5 13 11.5 17 14 13 16.5 17 26.5 13 24 9
                       M4 14V22L14 26 24 22V14 M14 13V26 M4 9 1.5 5.5 11.5 1.5 14 5 16.5 1.5 26.5 5.5 24 9"
                    fill="none" stroke="currentColor" strokeWidth="2" strokeLinejoin="round" strokeLinecap="round" />
            </svg>
            <span>{packageId}</span>
          </div>
          <h1>{packageName}</h1>
          <p className="lede">Send a name to your Worker for a greeting.</p>
        </header>
        <section className="panel">
          <div className="editor">
            <label htmlFor="name">Your name</label>
            <div className="controls">
              <input id="name" placeholder={defaultName} enterKeyHint="send" autoComplete="off"
                     value={name} onChange={event => setName(event.currentTarget.value)}
                     onKeyDown={event => {
                       if (event.key === "Enter" && !event.repeat && !event.nativeEvent.isComposing) {
                         event.preventDefault();
                         send();
                       }
                     }} />
              <button type="button" disabled={busy} onClick={send}>
                <span>{busy ? "Sending…" : "Say hello"}</span>
                <svg width="18" height="18" viewBox="0 0 18 18" aria-hidden="true">
                  <path d="M2 9H16 M10 3 16 9 10 15" fill="none" stroke="currentColor" strokeWidth="2"
                        strokeLinejoin="round" strokeLinecap="round" />
                </svg>
              </button>
            </div>
          </div>
          <div className={`status status--${status.kind}`}>
            <div className="status__label"><span className="status__signal" /><span>Worker reply</span></div>
            <output className="status__message" htmlFor="name" aria-live="polite">{status.message}</output>
          </div>
        </section>
      </div>
    </main>
  );
}
