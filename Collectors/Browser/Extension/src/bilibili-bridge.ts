/// <reference lib="dom" />

(() => {
  const installed = Symbol.for("orisumi.bilibili.bridge");
  if (Reflect.has(window, installed)) return;
  Reflect.set(window, installed, true);

  const { check, object, array, bounded, token, shape } = bridgeChecks();
  const path = check(v => ["endpoint", "request", "data", "item", "initial_state"].includes(v));
  const schema = object({ schema: bounded(object({ variants: array(object({ path, value: token, shape })) })) });
  const diagnostic = bounded(object({
    evidence: check(v => v === "schema_broken"), reason: check(v => v === "hook"),
  }));
  document.addEventListener("orisumi:bilibili", event => {
    if (!chrome.runtime?.id) return;
    const { kind, data } = (event as CustomEvent).detail ?? {};
    if (kind !== "schema" && kind !== "diagnostic") return;
    try {
      const payload = (kind === "schema" ? schema : diagnostic)(data, "data");
      void chrome.runtime.sendMessage({ type: "bilibili", kind, data: payload }).catch(() => {});
    } catch { /* Drop undeclared and oversized page signals. */ }
  });
})();
