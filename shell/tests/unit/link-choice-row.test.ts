// @vitest-environment happy-dom
// One link row (LinkChoiceRow.vue): what the file says about a Connection or integration, as plain text, and the choice of
// what to link it to here; and the choices kept behind it (linkChoices.ts).
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { ref } from 'vue';
import LinkChoiceRow from '../../src/renderer/src/components/LinkChoiceRow.vue';
import { defaultPick, linkTypeWords, toChoices, useLinkChoices, type LinkPick } from '../../src/renderer/src/linkChoices';
import type { ImportLink } from '../../src/shared/coreTypes';
import { candidate, chooseLink, importLink } from './link-fixtures';
import { scopedCss } from './scoped-css';

const row = (link: ImportLink, pick: LinkPick = defaultPick(link), disabled = false) => mount(LinkChoiceRow, { props: { link, pick, disabled } });
const text = (w: ReturnType<typeof row>, t: string) => w.get(`[data-test=${t}]`).text();
const checked = (w: ReturnType<typeof row>) => w.findAll('input[type=radio]').findIndex((r) => (r.element as HTMLInputElement).checked);

describe('the link row', () => {
  it('says the type, name, service, account, Connection, what needs it, the note and what was left out', () => {
    const w = row(importLink({ hidden: ['address', 'note', 'other'] }));
    expect(w.text()).toContain('API:');
    expect(text(w, 'link-name')).toBe('Billing');
    expect(text(w, 'link-service')).toBe('Service: https://api.example.com/v1');
    expect(text(w, 'link-account')).toBe('Account: ann@example.com');
    expect(text(w, 'link-connection')).toBe('Uses the Connection: Billing login');
    expect(text(w, 'link-needed-by')).toBe('Needed by: the team, program build');
    expect(text(w, 'link-note')).toBe('Note in the file: Get the key under Account > API');
    expect(text(w, 'link-hidden')).toBe('Left out of the file as a possible secret: the address, the note, other');
  });

  it('an unknown service or account says so; an integration with no sign-in has no account line', () => {
    const w = row(importLink({ service: '', account: null }));
    expect(text(w, 'link-service')).toBe('Service: not known');
    expect(text(w, 'link-account')).toBe('Account: not known');
    expect(row(importLink({ account: null, fields: [], connection: null })).find('[data-test=link-account]').exists()).toBe(false);
  });

  it('the suggested one is preselected; the others and Later are labelled radio buttons that emit the choice', async () => {
    const link = importLink({ candidates: [candidate(), candidate({ id: 8, name: 'Billing US', account: 'bob@example.com', match: 'otherAccount' })] });
    const w = row(link);
    expect(checked(w)).toBe(0);
    const options = w.findAll('[data-test=link-option]');
    expect(options[1].text()).toContain('Billing US');
    expect(options[1].text()).toContain('bob@example.com');
    expect(options[1].text()).toContain('another account');
    const radios = w.findAll('input[type=radio]');
    expect(new Set(radios.map((r) => r.attributes('name'))).size).toBe(1);
    for (const r of radios) expect(r.element.closest('label')).not.toBeNull();
    await radios[1].trigger('change');
    await radios[2].trigger('change');
    expect(w.emitted('pick')).toEqual([[{ targetId: 8, withRules: false }], [{ targetId: null, withRules: false }]]);
  });

  it('two rows never share a radio group', () => {
    const w = mount({ components: { LinkChoiceRow }, setup: () => ({ a: importLink(), b: chooseLink(), later: { targetId: null, withRules: false } }),
      template: '<div><LinkChoiceRow :link="a" :pick="later" /><LinkChoiceRow :link="b" :pick="later" /></div>' });
    const names = w.findAll('[data-test=link-later] input').map((r) => r.attributes('name'));
    expect(names[0]).not.toBe(names[1]);
  });

  it('choose and checkByName start on Later, also when the core names a suggestion', () => {
    for (const state of ['choose', 'checkByName'] as const) {
      const w = row(chooseLink({ state, suggestedId: 11 }));
      expect(checked(w), state).toBe(2);
    }
    const w = row(chooseLink());
    expect(w.findAll('[data-test=link-option]')[1].text()).toContain('the account could not be confirmed');
    expect(w.findAll('[data-test=link-option]')[1].text()).toContain('does not work now');
    const old = row(importLink({ state: 'checkByName', suggestedId: null, candidates: [candidate({ match: 'nameOnly' })] }));
    expect(old.get('legend').text()).toContain('check that this is the same service');
    expect(old.get('[data-test=link-option]').text()).toContain('only the name is the same');
  });

  it('missing: Not on this computer, with what its sign-in asks for, and no choice; differs is shown', () => {
    const w = row(importLink({ state: 'missing', candidates: [], suggestedId: null, differs: 'Billing here is https://other.example.com' }));
    expect(text(w, 'link-missing')).toContain('Not on this computer');
    expect(text(w, 'link-fields')).toBe('Its sign-in asks for: API token');
    expect(text(w, 'link-scopes')).toBe('Scopes: read');
    expect(text(w, 'link-note')).toContain('Account > API');
    expect(text(w, 'link-differs')).toBe('Billing here is https://other.example.com');
    expect(w.find('input').exists()).toBe(false);
  });

  it('ready and viaIntegration are plain lines with nothing to choose, even if candidates come along', () => {
    for (const [state, line] of [['ready', 'link-ready'], ['viaIntegration', 'link-via']] as const) {
      const w = row(importLink({ state, rules: ['list_*'] }));
      expect(w.find(`[data-test=${line}]`).exists(), state).toBe(true);
      expect(w.find('[data-test=link-missing]').exists(), state).toBe(false);
      expect(w.find('input').exists(), state).toBe(false);
    }
  });

  it('ready: a CLI says that the command is on for every team, not that the account is the same; the other types keep theirs', () => {
    expect(text(row(importLink({ type: 'cli', state: 'ready' })), 'link-ready')).toBe('Nothing to do: this command is on for every team here.');
    for (const type of ['connection', 'mcp', 'api', 'website', 'email'] as const) {
      expect(text(row(importLink({ type, state: 'ready' })), 'link-ready'), type).toBe('Nothing to do: the team can already use this service and account here.');
    }
  });

  it('the rules have their own box, unticked; it needs a link, and Later unticks it', async () => {
    const link = importLink({ rules: ['list_*', 'get_*'] });
    const w = row(link);
    expect(w.findAll('[data-test=link-rules] li').map((l) => l.text())).toEqual(['list_*', 'get_*']);
    const box = w.get('[data-test=link-with-rules]');
    expect((box.element as HTMLInputElement).checked).toBe(false);
    await box.setValue(true);
    expect(w.emitted('pick')![0]).toEqual([{ targetId: 7, withRules: true }]);
    await w.setProps({ pick: { targetId: 7, withRules: true } });
    await w.get('[data-test=link-later] input').trigger('change');
    expect(w.emitted('pick')![1]).toEqual([{ targetId: null, withRules: false }]);
    await w.setProps({ pick: { targetId: null, withRules: false } });
    expect(w.get('[data-test=link-with-rules]').attributes('disabled')).toBeDefined();
    expect(row(importLink()).find('[data-test=link-rules]').exists()).toBe(false);
  });

  it('disabled holds every control', () => {
    expect(row(importLink({ rules: ['a'] }), undefined, true).get('fieldset').attributes('disabled')).toBeDefined();
  });

  it('everything from the file is plain text: no element, link or address comes out of it', () => {
    const html = '<img src=x onerror="alert(1)"><a href="javascript:alert(1)">x</a>';
    const js = 'javascript:alert(1)';
    for (const evil of [html, js]) {
      for (const state of ['suggested', 'missing', 'ready'] as const) {
        const w = row(importLink({
          state, name: evil, service: evil, account: evil, connection: evil, neededBy: [evil], note: evil, hidden: [evil], rules: [evil], differs: evil,
          fields: [{ key: 'k', label: evil, secret: true }], scopes: [evil], candidates: [candidate({ name: evil, service: evil, account: evil })],
        }));
        for (const t of ['link-name', 'link-service', 'link-note', 'link-account', 'link-differs']) expect(text(w, t), `${state} ${t}`).toContain(evil);
        expect(w.find('a, img, script, iframe, [href], [src], [onerror]').exists(), state).toBe(false);
      }
    }
  });

  it('CSS: long unbroken text wraps and nothing holds the row wider than a phone', () => {
    const css = scopedCss('LinkChoiceRow.vue');
    const w = row(importLink());
    expect(css(w.element, 'overflow-wrap')).toBe('anywhere');
    expect(css(w.element, 'min-width')).toBe('0');
    expect(css(w.get('fieldset').element, 'min-width')).toBe('0');
    expect(css(w.get('.text').element, 'min-width')).toBe('0');
  });

  it('the types in plain words; one this window does not know is shown as sent', () => {
    expect(['connection', 'cli', 'mcp', 'api', 'website', 'email', 'constructor'].map(linkTypeWords))
      .toEqual(['Connection', 'CLI', 'MCP server', 'API', 'Website', 'Mailbox', 'constructor']);
  });
});

describe('the choices', () => {
  const setup = (first: ImportLink[]) => { const links = ref<ImportLink[] | null>(first); return { links, ...useLinkChoices(() => links.value) }; };

  it('starts with the suggested ones only', () => {
    const c = setup([importLink(), chooseLink(), importLink({ key: 'x', state: 'ready' })]);
    expect(toChoices(c.chosen.value)).toEqual([{ key: 'api:3', targetId: 7, withRules: false }]);
  });

  it('a suggestion that is not among the candidates is not linked', () => {
    expect(toChoices(setup([importLink({ suggestedId: 99 })]).chosen.value)).toEqual([]);
  });

  it('a choice, Later included, survives a new answer and a failed one', () => {
    const c = setup([importLink(), chooseLink()]);
    c.setPick(importLink(), { targetId: null, withRules: false });
    c.setPick(chooseLink(), { targetId: 12, withRules: false });
    c.links.value = null;
    expect(c.chosen.value).toEqual([]);
    c.links.value = [importLink(), chooseLink()];
    expect(toChoices(c.chosen.value)).toEqual([{ key: 'mcp:1', targetId: 12, withRules: false }]);
  });

  it('a chosen candidate that is gone leaves Later, not the suggestion, and does not come back by itself', () => {
    const two = [candidate(), candidate({ id: 8, name: 'Billing US' })];
    const c = setup([importLink({ candidates: two })]);
    c.setPick(importLink({ candidates: two }), { targetId: 8, withRules: false });
    c.links.value = [importLink()];
    expect(c.chosen.value).toEqual([]);
    c.links.value = [importLink({ candidates: two })];
    expect(c.chosen.value).toEqual([]);
  });

  it('a chosen candidate with another account now leaves Later', () => {
    const c = setup([chooseLink()]);
    c.setPick(chooseLink(), { targetId: 11, withRules: false });
    c.links.value = [chooseLink({ candidates: [candidate({ id: 11, name: 'Tickets A', account: 'eve@example.com' })] })];
    expect(c.chosen.value).toEqual([]);
  });

  it('the same key for another entry starts afresh', () => {
    const c = setup([chooseLink()]);
    c.setPick(chooseLink(), { targetId: 11, withRules: false });
    c.links.value = [chooseLink({ service: 'https://elsewhere.example.com' })];
    expect(c.chosen.value).toEqual([]);
  });

  it('withRules only for a linked entry that has rules; clear forgets everything', () => {
    const c = setup([importLink({ rules: ['a'] }), chooseLink()]);
    c.setPick(importLink({ rules: ['a'] }), { targetId: 7, withRules: true });
    c.setPick(chooseLink(), { targetId: 11, withRules: true });
    expect(toChoices(c.chosen.value).map((x) => x.withRules)).toEqual([true, false]);
    c.setPick(importLink({ rules: ['a'] }), { targetId: null, withRules: true });
    expect(toChoices(c.chosen.value).map((x) => x.key)).toEqual(['mcp:1']);
    c.clear();
    expect(toChoices(c.chosen.value)).toEqual([{ key: 'api:3', targetId: 7, withRules: false }]);
  });
});
