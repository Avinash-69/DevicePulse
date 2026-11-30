import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideHttpClient, withXhr } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';

import { SimulatorComponent } from './simulator.component';
import { environment } from '../../../environments/environment';
import { SimulatorStatus } from '../../core/models/api.models';

/**
 * The page's own logic: what the settings add up to, the presets, and the request it sends.
 * Created inside an injection context without rendering, so no polling timer starts.
 */
describe('SimulatorComponent', () => {
  let page: SimulatorComponent;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(withXhr()), provideHttpClientTesting(), provideRouter([])],
    });

    page = TestBed.runInInjectionContext(() => new SimulatorComponent());
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    page.ngOnDestroy();
    http.verify();
  });

  it('recalculates the estimate as the settings change', () => {
    expect(page.estimate()).toBe('About 120 readings a minute; stops after 60 seconds.');

    page.form.patchValue({ deviceCount: 100, rounds: 0 });

    expect(page.estimate()).toBe('About 1,200 readings a minute; runs until you press Stop.');
  });

  it('applies a preset and flags an inverted temperature range', () => {
    page.applyPreset(page.presets.find((p) => p.id === 'stress')!);

    expect(page.form.getRawValue()).toMatchObject({ deviceCount: 500, intervalSeconds: 2, rounds: 0 });
    expect(page.preset()).toBe('stress');
    expect(page.rangeInvalid()).toBe(false);

    page.form.patchValue({ temperatureMin: 50, temperatureMax: 40 });

    expect(page.rangeInvalid()).toBe(true);
  });

  it('sends percentages to the API as probabilities', () => {
    page.form.patchValue({ anomalyPercent: 10, failurePercent: 0 });
    page.start();

    const request = http.expectOne(`${environment.apiBaseUrl}/simulator/start`);
    expect(request.request.body).toMatchObject({ deviceCount: 10, anomalyProbability: 0.1, failureProbability: 0 });

    request.flush({ ...idle(), state: 'Running' });
    expect(page.active()).toBe(true);
  });

  it('draws the newest round at the right and marks rounds that raised alerts', () => {
    page.status.set({
      ...idle(),
      state: 'Running',
      recentRounds: [
        { round: 1, at: '', sent: 10, accepted: 10, rejected: 0, alertsRaised: 0, durationMs: 40 },
        { round: 2, at: '', sent: 10, accepted: 5, rejected: 0, alertsRaised: 2, durationMs: 45 },
      ],
    });

    const bars = page.bars();

    expect(bars.map((b) => b.x)).toEqual([580, 590]);
    expect(bars[0].h).toBe(70);
    expect(bars[1].h).toBe(35);
    expect(bars[1].alerts).toBe(2);
  });
});

function idle(): SimulatorStatus {
  return {
    state: 'Idle', settings: null, startedAt: null, endedAt: null, startedBy: null, devices: 0, round: 0,
    readingsSent: 0, accepted: 0, duplicates: 0, rejected: 0, alertsRaised: 0, dropoutsSkipped: 0,
    readingsPerSecond: 0, lastRoundMs: null, p50RoundMs: null, p95RoundMs: null, message: null, recentRounds: [],
  };
}
