// The Settings text "up to N requests waiting for you" repeats the core's limit; this fails when the two drift apart.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { MAX_WAITING_ASKS } from '../../src/shared/hostTasks';

describe('MAX_WAITING_ASKS', () => {
  it('equals the core limit of waiting program requests per team', () => {
    const cs = readFileSync(resolve(__dirname, '../../../core/src/Yawble.Core/Tasks/HostTaskService.cs'), 'utf8');
    const m = /MaxAsksPerTeamPerHour\s*=\s*(\d+)/.exec(cs);
    expect(m, 'MaxAsksPerTeamPerHour not found in HostTaskService.cs').not.toBeNull();
    expect(MAX_WAITING_ASKS).toBe(Number(m![1]));
  });
});
