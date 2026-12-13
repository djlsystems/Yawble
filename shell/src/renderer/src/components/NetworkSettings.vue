<script setup lang="ts">
import { onMounted, ref } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { CoreResult } from '../../../shared/methods';
import { errorText, resolveApi } from '../api';
import LoadingNote from './LoadingNote.vue';
import InfoTip from './InfoTip.vue';
import { networkTips } from '../settingsTips';

/**
 * Settings > Guardrails > Network: the built-in certificate-check (OCSP and CRL) hosts every run reaches over plain http without an
 * ask (network.certCheckHosts; core Gateway/CertCheckHosts.cs), read-only. Each host: its pattern (an exact name, or
 * "*.suffix" for any name under it, never the bare suffix), who runs it, and its path limit (pathPrefix; null = any
 * path). A failed read says so in a plain line, never an empty list.
 */
const props = defineProps<{ api?: YawbleApi }>();
const api = resolveApi(props.api);

type CertChecks = CoreResult<'network.certCheckHosts'>;
type Host = CertChecks['hosts'][number];

const list = ref<{ port: number; methods: string[]; hosts: Host[] } | null>(null);
const error = ref<string | null>(null);

/** The reply as the core sends it; anything else is a failed read (null), never a short or empty list. */
function parse(r: unknown): { port: number; methods: string[]; hosts: Host[] } | null {
  if (!r || typeof r !== 'object') return null;
  const o = r as Partial<CertChecks>;
  if (!Array.isArray(o.hosts)) return null;
  const hosts = o.hosts.filter((h): h is Host => !!h && typeof h === 'object' && typeof h.pattern === 'string' && h.pattern.length > 0)
    .map((h) => ({ pattern: h.pattern, authority: typeof h.authority === 'string' ? h.authority : '', pathPrefix: typeof h.pathPrefix === 'string' && h.pathPrefix ? h.pathPrefix : null }));
  const port = typeof o.port === 'number' && Number.isFinite(o.port) ? o.port : 80;
  const methods = Array.isArray(o.methods) ? o.methods.filter((m): m is string => typeof m === 'string' && m.length > 0) : [];
  return { port, methods: methods.length ? methods : ['GET', 'POST'], hosts };
}

onMounted(async () => {
  try {
    const parsed = parse(await api.call('network.certCheckHosts'));
    if (parsed) list.value = parsed;
    else error.value = 'the reply was not a list of hosts';
  } catch (e) { error.value = errorText(e); }
});

/** "only /pki/" for a host limited to a path; empty for any path. */
const pathLimit = (h: Host) => (h.pathPrefix ? `only ${h.pathPrefix}` : '');
</script>

<template>
  <section class="network-settings" data-test="settings-network">
    <h3>Certificate checks <InfoTip :text="networkTips.certChecks" label="Certificate checks" test="tip-network-cert-checks" /></h3>
    <p class="muted">
      Before trusting an https site, a program may ask the certificate's issuer whether it was revoked (OCSP or a CRL).
      Every run's gateway lets these hosts through without asking you. The list is built into the app and cannot be changed here.
    </p>
    <p v-if="error" class="plain-error" data-test="cert-check-error">Could not read the certificate-check hosts: {{ error }}</p>
    <LoadingNote v-else-if="!list" text="Loading the certificate-check hosts…" />
    <template v-else>
      <p class="small" data-test="cert-check-how">
        Plain http on port {{ list.port }} only, {{ list.methods.join(' or ') }} requests. A CONNECT (https), another port or
        another method to these hosts is handled like any other host.
        <InfoTip :text="networkTips.hosts" label="the certificate-check hosts" test="tip-network-hosts" />
      </p>
      <p v-if="!list.hosts.length" class="muted" data-test="cert-check-none">No certificate-check hosts are built in.</p>
      <ul v-else class="hosts" data-test="cert-check-hosts">
        <li v-for="h in list.hosts" :key="h.pattern" data-test="cert-check-host">
          <code class="pattern" data-test="cert-check-pattern">{{ h.pattern }}</code>
          <span class="authority" data-test="cert-check-authority">{{ h.authority }}</span>
          <span v-if="h.pathPrefix" class="limit" data-test="cert-check-path">{{ pathLimit(h) }}</span>
        </li>
      </ul>
    </template>
    <p class="gap" data-test="cert-check-gap">
      Known gap: oneocsp.microsoft.com (Microsoft's OCSP responder) is not listed: *.microsoft.com is allowed under /pki/ only,
      so its checks are refused like any other plain-http request.
    </p>
  </section>
</template>

<style scoped>
.network-settings { max-width: 760px; }
.hosts { list-style: none; padding: 0; margin: 8px 0; display: flex; flex-direction: column; gap: 4px; }
.hosts li { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 10px; font-size: 13px; }
.pattern { font: 12.5px ui-monospace, Consolas, monospace; overflow-wrap: anywhere; }
.authority { color: var(--ink-soft); }
.limit { font-size: 11.5px; padding: 0 6px; border-radius: 8px; border: 1px solid var(--line); color: var(--ink-soft); }
.gap { font-size: 12.5px; color: var(--ink-soft); }
.plain-error { color: var(--bad-ink); }
.muted { color: var(--muted); }
.small { font-size: 12.5px; }
</style>
