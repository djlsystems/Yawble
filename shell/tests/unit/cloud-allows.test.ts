// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import OnlyOnComputer from '../../src/renderer/src/components/OnlyOnComputer.vue';
import { applyCloudAllows, CLOUD_GROUP_LABEL, CLOUD_GROUPS, READ_GROUPS, cloudAllowed, cloudAllows, cloudBlocked, cloudLine, onlyOnComputerText } from '../../src/renderer/src/cloudAllows';
import { applyRemoteAccess, READ_ONLY_TITLE } from '../../src/renderer/src/remoteAccess';

// The Cloud Link groups as a remote view sees them: app.overview's cloudAllows, the one "only on the computer" line, and
// when a part of a screen is usable. The desktop window may always.

afterEach(() => { cloudAllows.value = null; applyRemoteAccess('full'); });

describe('the Cloud Link groups in a remote view', () => {
  it('names each group as the Cloud Link settings do, and says the line word for word as the core refuses', () => {
    expect(CLOUD_GROUPS.map((g) => CLOUD_GROUP_LABEL[g])).toEqual(['Host terminals and programs', 'Concierge actions', 'Installs and updates',
      'Credentials, connections and sign-ins', 'Backups and restore', 'Logs clean-up', 'Agent terminals and Debug runs', 'Work statistics']);
    expect(READ_GROUPS).toEqual(['workStats']);
    expect(onlyOnComputerText('workStats')).toBe("This can only be done on the computer. Turn on 'Work statistics' in Settings › Cloud Link on the computer to allow it here.");
    expect(onlyOnComputerText('backups')).toBe("This can only be done on the computer. Turn on 'Backups and restore' in Settings › Cloud Link on the computer to allow it here.");
  });

  it('keeps what the overview says, and takes a group as off until it says so', () => {
    const remote = { remote: true };
    expect(cloudAllowed(remote, 'logs')).toBe(false);
    applyCloudAllows({ cloudAllows: { logs: true, backups: 'yes' } });
    expect(cloudAllowed(remote, 'logs')).toBe(true);
    expect(cloudAllowed(remote, 'backups')).toBe(false); // only exactly true
    applyCloudAllows({ teams: [] }); // an answer without it
    expect(cloudAllows.value).toBeNull();
    expect(cloudAllowed(remote, 'logs')).toBe(false);
  });

  it('never stops the window', () => {
    for (const g of CLOUD_GROUPS) {
      expect(cloudAllowed({}, g)).toBe(true);
      expect(cloudBlocked({}, g)).toBeNull();
    }
  });

  it('shows the line where the group is off; a Visitor reads the read-only sentence instead', () => {
    expect(cloudBlocked({ remote: true }, 'installs')).toBe(onlyOnComputerText('installs'));
    expect(cloudLine('installs')).toBe(onlyOnComputerText('installs'));
    applyRemoteAccess('read');
    expect(cloudBlocked({ remote: true }, 'installs')).toBeNull();
    expect(cloudLine('installs')).toBe(READ_ONLY_TITLE);
  });

  it('takes Work statistics as on only for exactly workStats: true', () => {
    const remote = { remote: true };
    for (const given of [{ WorkStats: true }, { workStats: 'true' }, { workStats: 1 }, {}]) {
      applyCloudAllows({ cloudAllows: given });
      expect(cloudAllowed(remote, 'workStats'), JSON.stringify(given)).toBe(false);
    }
    applyCloudAllows({ cloudAllows: { workStats: true } });
    expect(cloudAllowed(remote, 'workStats')).toBe(true);
  });

  it('a Visitor whose overview shows Work statistics on may read it; off, the Visitor gets the line, not the read-only sentence', () => {
    applyRemoteAccess('read');
    const remote = { remote: true };
    // A Visitor's overview: the read groups that are on, every other group off.
    applyCloudAllows({ cloudAllows: { hostPrograms: false, conciergeActions: false, installs: false, credentials: false, backups: false, logs: false, agentTerminals: false, workStats: true } });
    expect(cloudAllowed(remote, 'workStats')).toBe(true);
    expect(cloudBlocked(remote, 'workStats')).toBeNull();
    expect(cloudBlocked(remote, 'logs')).toBeNull(); // a change group: v-change says read-only instead
    applyCloudAllows({ cloudAllows: { workStats: false } });
    expect(cloudAllowed(remote, 'workStats')).toBe(false);
    expect(cloudBlocked(remote, 'workStats')).toBe(onlyOnComputerText('workStats'));
    expect(cloudLine('workStats')).toBe(onlyOnComputerText('workStats'));
    expect(cloudLine('logs')).toBe(READ_ONLY_TITLE);
  });

  it('OnlyOnComputer shows the line while the group is off and nothing once it is on', async () => {
    const w = mount(OnlyOnComputer, { props: { api: { remote: true }, group: 'credentials' } });
    expect(w.get('[data-test=only-on-computer]').text()).toBe(onlyOnComputerText('credentials'));
    expect(w.get('[data-test=only-on-computer]').attributes('data-group')).toBe('credentials');
    applyCloudAllows({ cloudAllows: { credentials: true } });
    await flushPromises();
    expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);
    expect(mount(OnlyOnComputer, { props: { api: {}, group: 'credentials' } }).find('[data-test=only-on-computer]').exists()).toBe(false);
  });
});
