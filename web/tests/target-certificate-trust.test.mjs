import assert from 'node:assert/strict';
import test from 'node:test';
import { parseObservationTarget } from '../src/features/targets/targetResponseParser.ts';
import { registrationRequest, registeredTarget } from '../component-tests/onboardingFixture.mjs';

test('target receipts preserve administrator-approved trust without relabeling validation', () => {
  const target = registeredTarget(registrationRequest());
  for (const encryptionMode of ['mandatory_validated', 'mandatory_trust_server_certificate']) {
    assert.equal(parseObservationTarget({ ...target, encryptionMode }).encryptionMode, encryptionMode);
  }
  for (const encryptionMode of ['optional', 'disabled', 'trust_all', null]) {
    assert.throws(() => parseObservationTarget({ ...target, encryptionMode }));
  }
});

test('target receipts preserve the configured SQL identity mode', () => {
  const target = registeredTarget(registrationRequest());
  for (const authenticationMode of ['windows_integrated_service_identity', 'sql_password', 'entra_managed_identity', 'entra_workload_identity']) {
    assert.equal(parseObservationTarget({ ...target, authenticationMode }).authenticationMode, authenticationMode);
  }
  assert.throws(() => parseObservationTarget({ ...target, authenticationMode: 'unknown' }));
});
