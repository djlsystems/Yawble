import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

// Which declaration of a component's own <style scoped> wins on a mounted element. The test DOM does no layout and does not load
// the styles, so a layout test asks for the rule that causes the result, by the cascade: specificity, then order.
type Rule = { sel: string; decls: Record<string, string>; phone: boolean };

function parse(css: string): Rule[] {
  const out: Rule[] = [];
  const text = css.replace(/\/\*[\s\S]*?\*\//g, '');
  const walk = (body: string, phone: boolean) => {
    let i = 0;
    while (i < body.length) {
      const open = body.indexOf('{', i);
      if (open < 0) return;
      const head = body.slice(i, open).trim();
      let depth = 1;
      let end = open + 1;
      for (; end < body.length && depth > 0; end++) { if (body[end] === '{') depth++; else if (body[end] === '}') depth--; }
      const inner = body.slice(open + 1, end - 1);
      if (head.startsWith('@')) { if (head === '@media (max-width: 759.98px)') walk(inner, true); } else {
        const decls: Record<string, string> = {};
        for (const d of inner.split(';')) { const c = d.indexOf(':'); if (c > 0) decls[d.slice(0, c).trim()] = d.slice(c + 1).trim(); }
        for (const sel of head.split(',')) out.push({ sel: sel.trim(), decls, phone });
      }
      i = end;
    }
  };
  walk(text, false);
  return out;
}
/** Classes, attributes and pseudo-classes, then element names: enough for these components (no ids). */
const weight = (sel: string) => (sel.match(/\.[\w-]+|\[[^\]]*\]|:[\w-]+/g)?.length ?? 0) * 100 + (sel.match(/(^|[\s>+~])[a-z][\w-]*/g)?.length ?? 0);
const matches = (el: Element, sel: string) => { try { return el.matches(sel); } catch { return false; } };

/** A lookup of the winning value of `prop` on `el`, at desktop width or (phone) below 760 px. */
export function scopedCss(component: string) {
  const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components', component), 'utf8').replace(/\r\n/g, '\n');
  const rules = parse(/<style scoped>([\s\S]*?)<\/style>/.exec(src)![1]!);
  return (el: Element, prop: string, phone = false): string | undefined => {
    let best = -1;
    let value: string | undefined;
    for (const r of rules) {
      if ((r.phone && !phone) || r.decls[prop] === undefined || !matches(el, r.sel)) continue;
      if (weight(r.sel) >= best) { best = weight(r.sel); value = r.decls[prop]; }
    }
    return value;
  };
}
