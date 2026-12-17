// Compiled into each isolated bridge. Page events are untrusted, so project
// declared fields before measuring the payload sent to the worker.
type Check = (value: unknown, field: string) => unknown;
function bridgeChecks() {
  type Shape = Record<string, Check>;
  class Invalid {
    constructor(readonly field: string, readonly bytes?: number) {}
  }
  const check = (valid: (v: any) => boolean): Check => (v, field) => {
    if (!valid(v)) throw new Invalid(field);
    return v;
  };
  const optional = (read: Check): Check => (v, field) => v === undefined ? undefined : read(v, field);
  const array = (read: Check): Check => (v, field) => {
    if (!Array.isArray(v)) throw new Invalid(field);
    return v.map(item => read(item, field));
  };
  const object = (fields: Shape): Check => (v, field) => {
    if (!v || typeof v !== "object" || Array.isArray(v)) throw new Invalid(field);
    const projected: Record<string, unknown> = {};
    for (const [key, read] of Object.entries(fields)) {
      const value = read(Reflect.get(v, key), key);
      if (value !== undefined) projected[key] = value;
    }
    return projected;
  };
  const bounded = (read: Check, json = true): Check => (v, field) => {
    const result = read(v, field);
    const bytes = new TextEncoder().encode(json ? JSON.stringify(result) : result as string).length;
    if (bytes > (json ? 64 : 100) * 1024) throw new Invalid(field, bytes);
    return result;
  };
  const name = /^[A-Za-z_][A-Za-z0-9_.-]{0,79}$/;
  const token = check(v => typeof v === "string" && name.test(v));
  const string = check(v => typeof v === "string");
  const bool = check(v => typeof v === "boolean");
  const number = check(v => Number.isSafeInteger(v) && v >= 0);
  // Even forged page events may only supply field names and value-free placeholders.
  const shape: Check = (row, field) => {
    if (!row || typeof row !== "object" || Array.isArray(row)) throw new Invalid(field);
    const projected: Record<string, unknown> = Object.create(null);
    for (const [key, value] of Object.entries(row)) {
      if (!name.test(key)) continue;
      projected[key] = value === null ? null : Array.isArray(value) ? [] :
        typeof value === "object" ? {} : typeof value === "string" ? "" : typeof value === "boolean" ? false : 0;
    }
    return projected;
  };
  return { Invalid, check, optional, array, object, bounded, token, string, bool, number, shape };
}
