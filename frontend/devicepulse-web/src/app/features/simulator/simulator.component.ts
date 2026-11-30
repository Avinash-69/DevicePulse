import {
  ChangeDetectionStrategy,
  Component,
  OnDestroy,
  OnInit,
  computed,
  inject,
  signal,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { map } from 'rxjs';

import { ApiService } from '../../core/services/api.service';
import { AuthService } from '../../core/auth/auth.service';
import { Permissions } from '../../core/auth/permissions';
import { NotificationService } from '../../core/services/notification.service';
import { messageFrom } from '../../core/interceptors/error.interceptor';
import { Device, SimulatorStatus, StartSimulationRequest } from '../../core/models/api.models';
import {
  IfPermittedComponent,
  PageHeaderComponent,
  StatComponent,
} from '../../shared/components/ui.components';

interface Preset {
  id: string;
  label: string;
  hint: string;
  devices: number;
  interval: number;
  rounds: number;
}

const IDLE: SimulatorStatus = {
  state: 'Idle', settings: null, startedAt: null, endedAt: null, startedBy: null, devices: 0, round: 0,
  readingsSent: 0, accepted: 0, duplicates: 0, rejected: 0, alertsRaised: 0, dropoutsSkipped: 0,
  readingsPerSecond: 0, lastRoundMs: null, p50RoundMs: null, p95RoundMs: null, message: null, recentRounds: [],
};

/** Columns in the per-round chart; the API keeps the same number of recent rounds. */
const CHART_SLOTS = 60;

/**
 * IoT simulator (§19, §20).
 *
 * The simulator runs inside the API, so this page drives it directly: choose a preset or tune a
 * run, press Start, and watch it here while its readings flow through the real pipeline — alert
 * rules, offline detection and the live dashboard. It reports only as SIM- devices, which it
 * registers itself, so simulated data never lands on real hardware.
 *
 * Status is polled rather than pushed: every 1.5s while a run is active, every 10s otherwise. A
 * missed poll makes the figures a moment late, never wrong, and the endpoint is a lock and a copy.
 */
@Component({
  selector: 'dp-simulator',
  standalone: true,
  imports: [ReactiveFormsModule, RouterLink, PageHeaderComponent, StatComponent, IfPermittedComponent],
  template: `
    <div class="page">
      <dp-page-header title="Simulator" [context]="headerContext()">
        <dp-if-permitted [permission]="perm.simulatorManage">
          @if (active()) {
            <button
              type="button"
              class="btn btn-danger"
              (click)="stop()"
              [disabled]="busy() || status().state === 'Stopping'"
            >
              @if (status().state === 'Stopping') {
                <span class="spinner"></span>
              }
              Stop
            </button>
          } @else {
            <button
              type="button"
              class="btn btn-primary"
              (click)="start()"
              [disabled]="busy() || form.invalid || rangeInvalid()"
            >
              @if (busy()) {
                <span class="spinner"></span>
              }
              Start simulation
            </button>
          }
        </dp-if-permitted>
      </dp-page-header>

      <div class="stack-lg">
        <!-- The run -->
        <section class="panel run" [attr.data-state]="status().state">
          <div class="panel-head">
            <span class="dot" aria-hidden="true"></span>
            <h2>{{ stateLabel() }}</h2>
            @if (status().startedBy) {
              <span class="text-2 small">{{ startedLine() }}</span>
            }
            <span class="spacer"></span>
            @if (elapsed()) {
              <span class="num small text-2" title="Elapsed">{{ elapsed() }}</span>
            }
          </div>

          <div class="panel-body stack">
            @if (status().message) {
              <p class="note" [class.note-danger]="status().state === 'Failed'">{{ status().message }}</p>
            }

            @if (status().state === 'Idle') {
              <p class="text-2 small intro">
                Nothing has run yet. Pick a preset below and press <strong>Start simulation</strong>.
                Devices named SIM-0001, SIM-0002… are registered for you, and their readings go
                through the same pipeline as real hardware: alert rules, offline detection and the
                live dashboard.
              </p>
            } @else {
              <div class="readouts">
                <dp-stat label="Readings accepted" [value]="n(status().accepted)" [hint]="acceptedHint()" lead />
                <dp-stat label="Devices" [value]="n(status().devices)" />
                <dp-stat label="Round" [value]="roundLabel()" />
                <dp-stat
                  label="Alerts raised"
                  [value]="n(status().alertsRaised)"
                  [color]="status().alertsRaised > 0 ? 'var(--danger)' : ''"
                />
                <dp-stat label="Throughput" [value]="status().readingsPerSecond + '/s'" />
                <dp-stat label="Round time" [value]="ms(status().p50RoundMs)" [hint]="'p95 ' + ms(status().p95RoundMs)" />
              </div>

              <figure class="rounds">
                <figcaption class="small text-2">
                  Readings accepted per round, last {{ chartSlots }}
                  <span class="spacer"></span>
                  <span><i class="key"></i>round raised an alert</span>
                </figcaption>

                @if (bars().length === 0) {
                  <p class="text-2 small">The first round is on its way.</p>
                } @else {
                  <svg viewBox="0 0 600 72" preserveAspectRatio="none" role="img" [attr.aria-label]="chartLabel()">
                    @for (bar of bars(); track bar.round) {
                      <rect
                        [attr.x]="bar.x"
                        [attr.y]="bar.y"
                        width="7"
                        [attr.height]="bar.h"
                        [class.alert]="bar.alerts > 0"
                        [class.bad]="bar.rejected > 0"
                      >
                        <title>Round {{ bar.round }}: {{ bar.accepted }} accepted, {{ bar.alerts }} alert(s), {{ bar.ms }} ms</title>
                      </rect>
                    }
                  </svg>
                }
              </figure>

              <p class="small text-2 links">
                Watch the effect on the
                <a routerLink="/dashboard">dashboard</a>,
                <a routerLink="/alerts">alerts</a> and
                <a routerLink="/devices" [queryParams]="{ search: 'SIM-' }">simulated devices</a>.
              </p>
            }
          </div>
        </section>

        <div class="split">
          <!-- Settings -->
          <dp-if-permitted [permission]="perm.simulatorManage">
            <section class="panel">
              <div class="panel-head">
                <h2>Run settings</h2>
                <span class="spacer"></span>
                @if (active()) {
                  <span class="badge badge-neutral">locked while running</span>
                }
              </div>

              <form class="panel-body stack" [formGroup]="form" (ngSubmit)="start()">
                <fieldset class="stack" [disabled]="active() || busy()" (input)="preset.set('custom')">
                  <div class="presets" role="radiogroup" aria-label="Preset">
                    @for (p of presets; track p.id) {
                      <button
                        type="button"
                        role="radio"
                        class="preset"
                        [class.active]="preset() === p.id"
                        [attr.aria-checked]="preset() === p.id"
                        (click)="applyPreset(p)"
                      >
                        <strong>{{ p.label }}</strong>
                        <span>{{ p.hint }}</span>
                      </button>
                    }
                  </div>

                  <div class="grid-three">
                    <div class="field">
                      <label for="deviceCount">Devices</label>
                      <input id="deviceCount" type="number" min="1" max="1000" [formControl]="form.controls.deviceCount" />
                    </div>

                    <div class="field">
                      <label for="interval">Every (seconds)</label>
                      <input id="interval" type="number" min="1" max="3600" [formControl]="form.controls.intervalSeconds" />
                    </div>

                    <div class="field">
                      <label for="rounds">Rounds</label>
                      <input id="rounds" type="number" min="0" [formControl]="form.controls.rounds" />
                    </div>
                  </div>

                  <p class="estimate small">{{ estimate() }}</p>

                  <details>
                    <summary class="small">Advanced: sensor behaviour</summary>

                    <div class="grid-three advanced">
                      <div class="field">
                        <label for="tempMin">Temperature min (°C)</label>
                        <input id="tempMin" type="number" step="any" [formControl]="form.controls.temperatureMin" />
                      </div>

                      <div class="field">
                        <label for="tempMax">Temperature max (°C)</label>
                        <input id="tempMax" type="number" step="any" [formControl]="form.controls.temperatureMax" />
                      </div>

                      <div class="field">
                        <label for="drain">Battery drain / reading (%)</label>
                        <input id="drain" type="number" min="0" max="10" step="0.01" [formControl]="form.controls.batteryDrain" />
                      </div>

                      <div class="field">
                        <label for="anomaly">Spike chance (%)</label>
                        <input id="anomaly" type="number" min="0" max="100" step="0.5" [formControl]="form.controls.anomalyPercent" />
                        <span class="field-hint">A reading above the range, to trip alert rules.</span>
                      </div>

                      <div class="field">
                        <label for="failure">Dropout chance (%)</label>
                        <input id="failure" type="number" min="0" max="100" step="0.5" [formControl]="form.controls.failurePercent" />
                        <span class="field-hint">A device goes quiet for a while, to test offline detection.</span>
                      </div>

                      <div class="field">
                        <label for="seed">Random seed</label>
                        <input id="seed" type="number" [formControl]="form.controls.randomSeed" />
                        <span class="field-hint">Same seed, same readings.</span>
                      </div>
                    </div>
                  </details>

                  @if (rangeInvalid()) {
                    <span class="field-error">Temperature min must be below max.</span>
                  }
                  @if (form.invalid) {
                    <span class="field-error">Up to 1000 devices, at least 1 second apart, percentages from 0 to 100.</span>
                  }
                </fieldset>
              </form>
            </section>
          </dp-if-permitted>

          <!-- Single reading -->
          <dp-if-permitted [permission]="perm.telemetryIngest">
            <section class="panel">
              <div class="panel-head">
                <h2>Send one reading</h2>
                <span class="spacer"></span>
                <span class="text-2 small">test a rule without a run</span>
              </div>

              <form [formGroup]="manualForm" (ngSubmit)="sendOne()">
                <div class="panel-body stack">
                  <div class="field">
                    <label for="manualDevice">Device</label>
                    <select id="manualDevice" [formControl]="manualForm.controls.deviceId">
                      <option [value]="0" disabled>Choose a device</option>
                      @for (device of devices(); track device.deviceId) {
                        <option [value]="device.deviceId">{{ device.deviceName }} ({{ device.deviceCode }})</option>
                      }
                    </select>
                  </div>

                  <div class="grid-three">
                    <div class="field">
                      <label for="manualTemp">Temperature (°C)</label>
                      <input id="manualTemp" type="number" step="any" [formControl]="manualForm.controls.temperature" />
                    </div>

                    <div class="field">
                      <label for="manualBattery">Battery (%)</label>
                      <input id="manualBattery" type="number" min="0" max="100" step="any" [formControl]="manualForm.controls.battery" />
                    </div>

                    <div class="field">
                      <label for="manualSignal">Signal (dBm)</label>
                      <input id="manualSignal" type="number" min="-150" max="0" [formControl]="manualForm.controls.signalStrength" />
                    </div>
                  </div>

                  @if (manualError()) {
                    <span class="field-error">{{ manualError() }}</span>
                  }

                  @if (lastResult(); as result) {
                    <p class="note" [class.note-ok]="!result.duplicate">
                      @if (result.duplicate) {
                        Recognised as a retry and discarded.
                      } @else {
                        Reading {{ result.telemetryId }} accepted.
                        @if (result.alertsRaised > 0) {
                          <strong>{{ result.alertsRaised }} alert(s) raised.</strong>
                        } @else {
                          No rule matched.
                        }
                      }
                    </p>
                  }
                </div>

                <div class="panel-foot row">
                  <span class="spacer"></span>
                  <button type="submit" class="btn" [disabled]="sending()">
                    @if (sending()) {
                      <span class="spinner"></span>
                    }
                    Send reading
                  </button>
                </div>
              </form>
            </section>
          </dp-if-permitted>
        </div>

        @if (!canManage()) {
          <p class="text-2 small">Starting and stopping runs needs the <em>Control simulator</em> permission.</p>
        }
      </div>
    </div>
  `,
  changeDetection: ChangeDetectionStrategy.Eager,
  styles: [
    `
      .run .panel-head { gap: var(--sp-2); }

      .dot { width: 8px; height: 8px; border-radius: 50%; background: var(--line-strong); flex: none; }
      .run[data-state='Running'] .dot { background: var(--ok); animation: pulse 1.6s ease-in-out infinite; }
      .run[data-state='Starting'] .dot,
      .run[data-state='Stopping'] .dot { background: var(--warn); }
      .run[data-state='Failed'] .dot { background: var(--danger); }

      @keyframes pulse { 50% { opacity: 0.35; } }

      .intro { margin: 0; max-width: 70ch; }

      .note {
        margin: 0;
        padding: var(--sp-2) var(--sp-3);
        font-size: var(--fs-sm);
        color: var(--info);
        background: var(--info-wash);
        border-radius: var(--r-md);
      }
      .note-ok { color: var(--ok); background: var(--ok-wash); }
      .note-danger { color: var(--danger); background: var(--danger-wash); }

      .rounds { margin: 0; }
      .rounds figcaption { display: flex; gap: var(--sp-2); align-items: center; margin-bottom: var(--sp-2); }
      .rounds svg { display: block; width: 100%; height: 72px; }
      .rounds rect { fill: var(--accent); opacity: 0.75; }
      .rounds rect.alert { fill: var(--danger); opacity: 1; }
      .rounds rect.bad { fill: var(--warn); }
      .key { display: inline-block; width: 8px; height: 8px; margin-right: 4px; background: var(--danger); border-radius: 1px; }

      .links { margin: 0; }

      fieldset { margin: 0; padding: 0; border: 0; min-width: 0; }

      .presets { display: grid; gap: var(--sp-2); grid-template-columns: repeat(4, minmax(0, 1fr)); }

      .preset {
        display: grid;
        gap: 2px;
        padding: var(--sp-2) var(--sp-3);
        text-align: left;
        font: inherit;
        color: var(--text);
        background: var(--panel);
        border: 1px solid var(--line-strong);
        border-radius: var(--r-md);
        cursor: pointer;
      }
      .preset span { font-size: var(--fs-meta); color: var(--text-2); }
      .preset:hover:not(:disabled) { border-color: var(--accent-line); }
      .preset.active { border-color: var(--accent); box-shadow: inset 0 0 0 1px var(--accent); background: var(--accent-wash); }
      .preset:disabled { cursor: not-allowed; opacity: 0.6; }

      .grid-three { display: grid; gap: var(--sp-3); grid-template-columns: repeat(3, minmax(0, 1fr)); }
      .advanced { margin-top: var(--sp-3); }

      .estimate { margin: 0; color: var(--text-2); }

      details summary { cursor: pointer; color: var(--text-2); }

      @media (max-width: 900px) {
        .presets { grid-template-columns: repeat(2, minmax(0, 1fr)); }
      }

      @media (max-width: 600px) {
        .grid-three { grid-template-columns: 1fr; }
      }
    `,
  ],
})
export class SimulatorComponent implements OnInit, OnDestroy {
  private readonly api = inject(ApiService);
  private readonly auth = inject(AuthService);
  private readonly notifications = inject(NotificationService);
  private readonly fb = inject(FormBuilder);

  readonly perm = Permissions;
  readonly chartSlots = CHART_SLOTS;

  readonly presets: Preset[] = [
    { id: 'quick', label: 'Quick test', hint: '10 devices · 1 minute', devices: 10, interval: 5, rounds: 12 },
    { id: 'steady', label: 'Steady fleet', hint: '100 devices · every 5s', devices: 100, interval: 5, rounds: 0 },
    { id: 'stress', label: 'Stress', hint: '500 devices · every 2s', devices: 500, interval: 2, rounds: 0 },
    { id: 'custom', label: 'Custom', hint: 'your own settings', devices: 0, interval: 0, rounds: 0 },
  ];

  readonly status = signal<SimulatorStatus>(IDLE);
  readonly busy = signal(false);
  readonly preset = signal('quick');

  /** Ticks with every poll, so the elapsed time advances while a run is going. */
  private readonly now = signal(Date.now());
  private pollTimer: ReturnType<typeof setTimeout> | undefined;
  private destroyed = false;
  private formLoadedFromRun = false;

  readonly devices = signal<Device[]>([]);
  readonly sending = signal(false);
  readonly manualError = signal<string | null>(null);
  readonly lastResult = signal<{ telemetryId: number; duplicate: boolean; alertsRaised: number } | null>(null);

  readonly form = this.fb.nonNullable.group({
    deviceCount: [10, [Validators.required, Validators.min(1), Validators.max(1000)]],
    intervalSeconds: [5, [Validators.required, Validators.min(1), Validators.max(3600)]],
    rounds: [12, [Validators.required, Validators.min(0)]],
    temperatureMin: [18, [Validators.required]],
    temperatureMax: [45, [Validators.required]],
    anomalyPercent: [5, [Validators.required, Validators.min(0), Validators.max(100)]],
    failurePercent: [2, [Validators.required, Validators.min(0), Validators.max(100)]],
    batteryDrain: [0.05, [Validators.required, Validators.min(0), Validators.max(10)]],
    randomSeed: [1337, [Validators.required]],
  });

  /** The form as a signal, so the estimate and the range check follow every keystroke. */
  private readonly formValue = toSignal(this.form.valueChanges.pipe(map(() => this.form.getRawValue())), {
    initialValue: this.form.getRawValue(),
  });

  readonly manualForm = this.fb.nonNullable.group({
    deviceId: [0, [Validators.min(1)]],
    temperature: [47, [Validators.required]],
    battery: [55, [Validators.required, Validators.min(0), Validators.max(100)]],
    signalStrength: [-65, [Validators.required, Validators.min(-150), Validators.max(0)]],
  });

  readonly canManage = computed(() => this.auth.has(Permissions.simulatorManage));

  readonly active = computed(() => ['Starting', 'Running', 'Stopping'].includes(this.status().state));

  readonly stateLabel = computed(() => {
    switch (this.status().state) {
      case 'Idle': return 'Not running';
      case 'Starting': return 'Preparing devices…';
      case 'Running': return 'Running';
      case 'Stopping': return 'Stopping…';
      case 'Stopped': return 'Stopped';
      case 'Failed': return 'Failed';
    }
  });

  readonly headerContext = computed(() => {
    const s = this.status();
    return s.state === 'Running' ? `${s.devices} devices · round ${s.round}` : '';
  });

  readonly startedLine = computed(() => {
    const s = this.status();
    const at = s.startedAt ? new Date(s.startedAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '';
    return `by ${s.startedBy} at ${at}`;
  });

  readonly elapsed = computed(() => {
    const s = this.status();
    if (!s.startedAt) return '';

    const end = s.endedAt ? Date.parse(s.endedAt) : this.now();
    const total = Math.max(0, Math.floor((end - Date.parse(s.startedAt)) / 1000));
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const sec = String(total % 60).padStart(2, '0');

    return h > 0 ? `${h}:${String(m).padStart(2, '0')}:${sec}` : `${m}:${sec}`;
  });

  readonly roundLabel = computed(() => {
    const s = this.status();
    const total = s.settings?.rounds ?? 0;
    return total > 0 ? `${s.round} / ${total}` : String(s.round);
  });

  readonly acceptedHint = computed(() => {
    const s = this.status();
    const parts: string[] = [];
    if (s.rejected > 0) parts.push(`${this.n(s.rejected)} rejected`);
    if (s.dropoutsSkipped > 0) parts.push(`${this.n(s.dropoutsSkipped)} dropouts`);
    return parts.join(' · ') || 'none rejected';
  });

  readonly bars = computed(() => {
    const rounds = this.status().recentRounds.slice(-CHART_SLOTS);
    const max = Math.max(1, ...rounds.map((r) => r.accepted));
    const offset = CHART_SLOTS - rounds.length;

    // Newest on the right, like a strip chart; a round with nothing accepted still gets a sliver.
    return rounds.map((r, i) => {
      const h = Math.max(2, (r.accepted / max) * 70);
      return {
        round: r.round, accepted: r.accepted, alerts: r.alertsRaised, rejected: r.rejected, ms: r.durationMs,
        x: (offset + i) * 10, y: 72 - h, h,
      };
    });
  });

  readonly chartLabel = computed(() => {
    const rounds = this.status().recentRounds;
    const alerting = rounds.filter((r) => r.alertsRaised > 0).length;
    return `${rounds.length} recent rounds, ${alerting} of which raised alerts`;
  });

  readonly rangeInvalid = computed(() => {
    const { temperatureMin, temperatureMax } = this.formValue();
    return Number(temperatureMin) >= Number(temperatureMax);
  });

  /** What the chosen settings add up to, so 500 devices every second is a visible decision. */
  readonly estimate = computed(() => {
    const v = this.formValue();
    const devices = Number(v.deviceCount);
    const interval = Number(v.intervalSeconds);
    const rounds = Number(v.rounds);

    if (!(devices > 0 && interval > 0)) return '';

    const perMinute = Math.round((devices * 60) / interval);
    const length = rounds > 0 ? `stops after ${this.duration(rounds * interval)}` : 'runs until you press Stop';

    return `About ${this.n(perMinute)} readings a minute; ${length}.`;
  });

  ngOnInit(): void {
    this.poll();
    this.loadDevices();
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    clearTimeout(this.pollTimer);
  }

  applyPreset(preset: Preset): void {
    this.preset.set(preset.id);

    if (preset.id === 'custom') return;

    this.form.patchValue({ deviceCount: preset.devices, intervalSeconds: preset.interval, rounds: preset.rounds });
  }

  start(): void {
    if (this.form.invalid || this.rangeInvalid() || this.active()) return;

    const v = this.form.getRawValue();
    const request: StartSimulationRequest = {
      deviceCount: Number(v.deviceCount),
      intervalSeconds: Number(v.intervalSeconds),
      rounds: Number(v.rounds),
      temperatureMin: Number(v.temperatureMin),
      temperatureMax: Number(v.temperatureMax),
      anomalyProbability: Number(v.anomalyPercent) / 100,
      failureProbability: Number(v.failurePercent) / 100,
      batteryDrainPerReading: Number(v.batteryDrain),
      randomSeed: Number(v.randomSeed),
    };

    this.busy.set(true);

    this.api.startSimulator(request).subscribe({
      next: (status) => {
        this.busy.set(false);
        this.status.set(status);
        this.notifications.success('Simulation started.', `${request.deviceCount} devices every ${request.intervalSeconds}s.`);
        this.schedulePoll();
      },
      error: (error: unknown) => {
        this.busy.set(false);
        this.notifications.error(messageFrom(error, 'The simulation could not be started.'));
        this.poll();
      },
    });
  }

  stop(): void {
    this.busy.set(true);

    this.api.stopSimulator().subscribe({
      next: (status) => {
        this.busy.set(false);
        this.status.set(status);
        this.schedulePoll();
      },
      error: (error: unknown) => {
        this.busy.set(false);
        this.notifications.error(messageFrom(error, 'The simulation could not be stopped.'));
      },
    });
  }

  sendOne(): void {
    this.manualError.set(null);
    this.lastResult.set(null);

    if (this.manualForm.invalid) {
      this.manualForm.markAllAsTouched();
      this.manualError.set('Choose a device and provide a valid reading.');
      return;
    }

    const value = this.manualForm.getRawValue();
    this.sending.set(true);

    this.api
      .ingestTelemetry({
        deviceId: Number(value.deviceId),
        temperature: Number(value.temperature),
        battery: Number(value.battery),
        signalStrength: Number(value.signalStrength),
        // A fresh id each time, so this button is never mistaken for a retry and silently
        // deduplicated — which would look like the reading had been ignored.
        messageId: `ui-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
      })
      .subscribe({
        next: (result) => {
          this.sending.set(false);
          this.lastResult.set(result);

          if (result.alertsRaised > 0) {
            this.notifications.success(`${result.alertsRaised} alert(s) raised by that reading.`, 'Open the Alerts page to see them.');
          }
        },
        error: (error: unknown) => {
          this.sending.set(false);
          this.manualError.set(messageFrom(error, 'The reading was rejected.'));
        },
      });
  }

  n(value: number): string {
    return value.toLocaleString();
  }

  ms(value: number | null): string {
    return value === null ? '—' : `${Math.round(value)} ms`;
  }

  private poll(): void {
    this.api.getSimulatorStatus().subscribe({
      next: (status) => {
        const wasActive = this.active();

        this.status.set(status);
        this.now.set(Date.now());
        this.loadFormFromRun(status);

        // A run that just ended may have registered devices the manual form should offer.
        if (wasActive && !this.active()) this.loadDevices();

        this.schedulePoll();
      },
      error: () => this.schedulePoll(),
    });
  }

  private schedulePoll(): void {
    clearTimeout(this.pollTimer);
    if (this.destroyed) return;

    this.pollTimer = setTimeout(() => this.poll(), this.active() ? 1500 : 10_000);
  }

  /** On first load, show the settings of the current or last run rather than the defaults. */
  private loadFormFromRun(status: SimulatorStatus): void {
    if (this.formLoadedFromRun || !status.settings) return;

    this.formLoadedFromRun = true;
    const s = status.settings;

    this.form.patchValue({
      deviceCount: s.deviceCount,
      intervalSeconds: s.intervalSeconds,
      rounds: s.rounds,
      temperatureMin: s.temperatureMin,
      temperatureMax: s.temperatureMax,
      anomalyPercent: +(s.anomalyProbability * 100).toFixed(2),
      failurePercent: +(s.failureProbability * 100).toFixed(2),
      batteryDrain: s.batteryDrainPerReading,
      randomSeed: s.randomSeed,
    });

    const match = this.presets.find(
      (p) => p.devices === s.deviceCount && p.interval === s.intervalSeconds && p.rounds === s.rounds,
    );
    this.preset.set(match?.id ?? 'custom');
  }

  private loadDevices(): void {
    if (!this.auth.has(Permissions.deviceView)) return;

    // Only active devices, because a retired one cannot accept telemetry.
    this.api.getDevices({ pageSize: 200, lifecycleStatus: 'Active' }).subscribe({
      next: (page) => {
        this.devices.set(page.items);

        if (this.manualForm.controls.deviceId.value === 0 && page.items.length > 0) {
          this.manualForm.controls.deviceId.setValue(page.items[0].deviceId);
        }
      },
    });
  }

  private duration(seconds: number): string {
    if (seconds < 90) return `${seconds} seconds`;
    if (seconds < 5400) return `${Math.round(seconds / 60)} minutes`;
    return `${(seconds / 3600).toFixed(1)} hours`;
  }
}
