// @ts-check
import { greetingName } from "./name.mjs";
import "./styles.css";

/**
 * @param {import("@younics/sunder-sdk/ui").UiContext} view
 * @param {{ id: string, name: string }} metadata
 * @param {string} styles
 * @param {(name: string) => Promise<string>} greet
 * @param {{ heading: string, placeholder: string, action: (busy: boolean) => string }} labels
 */
export function greetingPanel(view, metadata, styles, greet, labels = {
  heading: "Worker reply", placeholder: "Sunder App", action: busy => busy ? "Sending…" : "Say hello",
}) {
  const panel = document.createElement("main");
  panel.className = "shell";
  // Only static markup goes here. Package metadata and Worker responses are text.
  panel.innerHTML = `
    <div class="content">
      <header>
        <div class="eyebrow">
          <svg width="28" height="28" viewBox="0 0 28 28" aria-hidden="true">
            <path d="M4 9 14 5 24 9 14 13Z M4 9 1.5 13 11.5 17 14 13 16.5 17 26.5 13 24 9
                     M4 14V22L14 26 24 22V14 M14 13V26 M4 9 1.5 5.5 11.5 1.5 14 5 16.5 1.5 26.5 5.5 24 9"
                  fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round" stroke-linecap="round"/>
          </svg>
          <span></span>
        </div>
        <h1></h1>
        <p class="lede">Send a name to your Worker for a greeting.</p>
      </header>
      <section class="panel">
        <div class="editor">
          <label for="name">Your name</label>
          <div class="controls">
            <input id="name" enterkeyhint="send" autocomplete="off">
            <button type="button">
              <span></span>
              <svg width="18" height="18" viewBox="0 0 18 18" aria-hidden="true">
                <path d="M2 9H16 M10 3 16 9 10 15" fill="none" stroke="currentColor" stroke-width="2"
                      stroke-linejoin="round" stroke-linecap="round"/>
              </svg>
            </button>
          </div>
        </div>
        <div class="status">
          <div class="status__label"><span class="status__signal"></span><span></span></div>
          <output class="status__message" for="name" aria-live="polite"></output>
        </div>
      </section>
    </div>`;
  const style = document.createElement("style");
  style.textContent = styles;
  panel.prepend(style);
  /** @param {string} selector */
  function find(selector) {
    const element = panel.querySelector(selector);
    if (!element) throw new Error(`Missing ${selector}`);
    return element;
  }
  find(".eyebrow span").textContent = metadata.id;
  find("h1").textContent = metadata.name;
  find(".status__label span:last-child").textContent = labels.heading;
  const input = /** @type {HTMLInputElement} */ (find("input"));
  const button = /** @type {HTMLButtonElement} */ (find("button"));
  const action = find("button span");
  const reply = find("output");
  const status = find(".status");
  input.placeholder = labels.placeholder;
  let removed = false;

  async function send() {
    if (button.disabled || removed || view.signal.aborted) return;
    const recipient = greetingName(input.value);
    if (recipient === null) {
      status.className = "status status--error";
      reply.textContent = "Enter a name of up to 256 characters.";
      return;
    }
    button.disabled = true;
    action.textContent = labels.action(true);
    status.className = "status";
    reply.textContent = "Waiting for the Worker…";
    try {
      const message = await greet(recipient);
      if (removed || view.signal.aborted) return;
      status.className = "status status--ready";
      reply.textContent = message;
    } catch {
      if (removed || view.signal.aborted) return;
      status.className = "status status--error";
      reply.textContent = "Couldn’t reach the Worker. Check package permissions and try again.";
    } finally {
      if (!removed && !view.signal.aborted) {
        button.disabled = false;
        action.textContent = labels.action(false);
      }
    }
  }
  button.onclick = send;
  input.onkeydown = event => {
    if (event.key === "Enter" && !event.repeat && !event.isComposing) {
      event.preventDefault();
      void send();
    }
  };
  /** @param {import("@younics/sunder-sdk/ui").UiTheme} value */
  function theme(value) { panel.style.colorScheme = value; }
  theme(view.theme);
  view.root.replaceChildren(panel);
  void send();
  return { theme, remove() { removed = true; panel.remove(); } };
}
