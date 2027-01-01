// @ts-check
/**
 * @param {import("@younics/sunder-sdk/ui").UiContext} view
 * @param {(message: string) => Promise<string>} greet
 */
export function greetingPanel(view, greet) {
  const panel = document.createElement("main");
  panel.style.cssText = "box-sizing:border-box;min-height:100%;padding:clamp(16px,5vw,36px);font:16px/1.5 system-ui";
  const heading = document.createElement("h1");
  heading.textContent = "Say hello";
  heading.style.cssText = "font-size:1.4rem;margin:0 0 1rem";
  const label = document.createElement("label");
  label.textContent = "Your name";
  const input = document.createElement("input");
  input.maxLength = 256;
  input.placeholder = "Sunder";
  input.style.cssText = "box-sizing:border-box;display:block;width:100%;max-width:28rem;padding:10px;font:inherit;border:1px solid #838383;border-radius:6px";
  label.append(input);
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = "Send";
  button.style.cssText = "font:inherit;margin:1rem 0;background:#f3be68;color:#171719;padding:10px 24px;border:0;border-radius:6px;cursor:pointer";
  const reply = document.createElement("output");
  reply.style.cssText = "display:block;overflow-wrap:anywhere";
  button.onclick = async () => {
    button.disabled = true;
    reply.textContent = "Sending…";
    try { reply.textContent = await greet(input.value.trim() || "Sunder"); }
    catch { reply.textContent = "Couldn’t reach the service. Check package permissions and try again."; }
    finally { button.disabled = false; }
  };
  input.onkeydown = event => {
    if (event.key === "Enter" && !event.repeat && !event.isComposing) {
      event.preventDefault();
      button.click();
    }
  };
  /** @param {import("@younics/sunder-sdk/ui").UiTheme} value */
  function theme(value) {
    panel.style.colorScheme = value;
    panel.style.background = value === "dark" ? "#242425" : "#f7f7f7";
    panel.style.color = value === "dark" ? "#f7f7f7" : "#242425";
  }
  theme(view.theme);
  panel.append(heading, label, button, reply);
  view.root.replaceChildren(panel);
  return { theme, remove: () => panel.remove() };
}
