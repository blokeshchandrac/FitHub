import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { SimulationApiService } from './simulation-api.service';
import { SimulationEngineService } from './simulation-engine.service';
import { SimulationPageComponent } from './simulation-page.component';
import { SimulationSceneService } from './simulation-scene.service';
import { SimulationEquipmentMapping, SimulationEventResponse, SimulationSensorResult } from './simulation.models';

describe('SimulationPageComponent connected clearance', () => {
  const machineId = 'EQ-TREADMILL-01';
  const ownerId = 'owner';
  const clearanceStartedAt = '2026-12-08T07:00:00.000Z';
  let fixture: ComponentFixture<SimulationPageComponent>;
  let engine: SimulationEngineService;
  let now: number;
  let sensor: SimulationSensorResult;
  const send = vi.fn<SimulationApiService['send']>();

  beforeEach(async () => {
    now = 0;
    sensor = 'AREA_CLEAR';
    vi.spyOn(performance, 'now').mockImplementation(() => now);
    vi.spyOn(Date, 'now').mockImplementation(() => Date.parse(clearanceStartedAt) + 29_000 + now);
    send.mockReset();
    await TestBed.configureTestingModule({ imports: [SimulationPageComponent] })
      .overrideComponent(SimulationPageComponent, {
        set: {
          template: '',
          providers: [
            SimulationEngineService,
            { provide: SimulationApiService, useValue: { lastBroadcast: signal(null), send, disconnectHub: vi.fn() } },
            { provide: SimulationSceneService, useValue: { observeSensor: () => ({ result: sensor, distanceMetres: 4 }), dispose: vi.fn() } },
          ],
        },
      }).compileComponents();
    fixture = TestBed.createComponent(SimulationPageComponent);
    engine = fixture.debugElement.injector.get(SimulationEngineService);
    engine.setMode('connected');
    engine.reconcileConnectedMachine(warning());
  });

  afterEach(() => {
    fixture.destroy();
    vi.restoreAllMocks();
  });

  it('retries an explicit early response at zero and waits for backend confirmation', async () => {
    send.mockResolvedValueOnce(response())
      .mockResolvedValueOnce(response({ allowed: false, code: 'CLEARANCE_NOT_ELAPSED', clearanceSecondsRemaining: 0 }))
      .mockResolvedValueOnce(response({ equipmentState: 'AVAILABLE', ownerMemberId: null, clearanceStartedAt: null, clearanceSecondsRemaining: null }));

    await frame(0);
    send.mockClear();
    await frame(1_000);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED']);
    expect(engine.selectedMachine()).toMatchObject({ state: 'CLEARANCE_WARNING', memberIds: [ownerId] });

    await frame(1_999);
    expect(sentEvents()).toHaveLength(1);
    await frame(2_000);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED', 'AUTOMATIC_RELEASE_COMPLETED']);
    expect(send.mock.calls.map(([request]) => request.expectedClearanceStartedAt)).toEqual([clearanceStartedAt, clearanceStartedAt]);
    expect(engine.selectedMachine()).toMatchObject({ state: 'AVAILABLE', memberIds: [] });
  });

  it('cancels the scheduled retry when a Member returns', async () => {
    await receiveEarlyRelease();
    sensor = 'PERSON_DETECTED';
    send.mockResolvedValueOnce(response({ code: 'CLEARANCE_COUNTDOWN_CANCELLED', equipmentState: 'OCCUPIED',
      presenceDetected: true, equipmentVersion: 2, clearanceStartedAt: null, clearanceSecondsRemaining: null }));
    await frame(1_500);
    await frame(2_500);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED', 'SENSOR_ZONE_ENTERED']);
    expect(engine.selectedMachine()).toMatchObject({ state: 'OCCUPIED', memberIds: [ownerId] });
  });

  it('honors the server wait when it reports more than one second remaining', async () => {
    send.mockResolvedValueOnce(response())
      .mockResolvedValueOnce(response({ allowed: false, code: 'CLEARANCE_NOT_ELAPSED', clearanceSecondsRemaining: 3 }))
      .mockResolvedValueOnce(response({ equipmentState: 'AVAILABLE', ownerMemberId: null, clearanceStartedAt: null, clearanceSecondsRemaining: null }));
    await frame(0);
    await frame(1_000);
    await frame(3_999);
    expect(sentEvents()).toEqual(['SENSOR_ZONE_EXITED', 'AUTOMATIC_RELEASE_COMPLETED']);
    await frame(4_000);
    expect(sentEvents()).toEqual(['SENSOR_ZONE_EXITED', 'AUTOMATIC_RELEASE_COMPLETED', 'AUTOMATIC_RELEASE_COMPLETED']);
    expect(engine.selectedMachine()?.state).toBe('AVAILABLE');
  });

  it('does not rearm the same warning on duplicate updates or a stale snapshot after release', async () => {
    await receiveEarlyRelease();
    engine.reconcileConnectedMachine(warning());
    engine.reconcileConnectedMachine(warning());
    let confirm!: (value: SimulationEventResponse) => void;
    send.mockImplementationOnce(() => new Promise(resolve => { confirm = resolve; }));
    const release = frame(2_000);
    await Promise.resolve();
    await Promise.resolve();
    fixture.componentInstance['onFrame'](2_100, 0);
    fixture.componentInstance['onFrame'](3_100, 0);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED', 'AUTOMATIC_RELEASE_COMPLETED']);
    confirm(response({ equipmentState: 'AVAILABLE', ownerMemberId: null, equipmentVersion: 2, clearanceStartedAt: null, clearanceSecondsRemaining: null }));
    await release;
    engine.reconcileConnectedMachine(warning());
    await frame(4_000);
    expect(sentEvents()).toHaveLength(2);
    expect(engine.selectedMachine()).toMatchObject({ state: 'AVAILABLE', memberIds: [] });
  });

  it('bounds retry attempts even if the server repeatedly reports the same warning as early', async () => {
    await receiveEarlyRelease();
    send.mockResolvedValue(response({ allowed: false, code: 'CLEARANCE_NOT_ELAPSED', clearanceSecondsRemaining: 0 }));
    for (const at of [2_000, 2_100, 3_000, 4_000, 5_000]) await frame(at);
    expect(sentEvents()).toEqual(Array(3).fill('AUTOMATIC_RELEASE_COMPLETED'));
    expect(engine.selectedMachine()?.state).toBe('CLEARANCE_WARNING');
  });

  it('does not retry unrelated transition rejections', async () => {
    send.mockResolvedValueOnce(response()).mockResolvedValueOnce(response({
      allowed: false, code: 'INVALID_TRANSITION', clearanceSecondsRemaining: 0,
    }));
    await frame(0);
    await frame(1_000);
    await frame(2_000);
    await frame(3_000);
    expect(sentEvents()).toEqual(['SENSOR_ZONE_EXITED', 'AUTOMATIC_RELEASE_COMPLETED']);
    expect(engine.selectedMachine()?.state).toBe('CLEARANCE_WARNING');
  });

  it('cancels the retry when the sensor faults', async () => {
    await receiveEarlyRelease();
    sensor = 'SENSOR_FAULT';
    send.mockResolvedValueOnce(response({ code: 'SENSOR_FAULT', equipmentState: 'OFFLINE_UNKNOWN',
      equipmentVersion: 2, clearanceStartedAt: null, clearanceSecondsRemaining: null }));
    await frame(1_500);
    await frame(3_000);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED', 'SENSOR_FAULT']);
  });

  it.each(['reset', 'leave Connected Mode'] as const)('cancels the retry on %s', async (action) => {
    await receiveEarlyRelease();
    if (action === 'reset') engine.reset();
    else engine.setMode('local');
    await frame(2_500);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED']);
  });

  async function receiveEarlyRelease(): Promise<void> {
    send.mockResolvedValueOnce(response())
      .mockResolvedValueOnce(response({ allowed: false, code: 'CLEARANCE_NOT_ELAPSED', clearanceSecondsRemaining: 0 }));
    await frame(0);
    send.mockClear();
    await frame(1_000);
    expect(sentEvents()).toEqual(['AUTOMATIC_RELEASE_COMPLETED']);
  }

  async function frame(at: number): Promise<void> {
    now = at;
    fixture.componentInstance['onFrame'](at, 0);
    await fixture.componentInstance['connectedEventQueues'].get(machineId);
  }

  function sentEvents(): string[] { return send.mock.calls.map(([request]) => request.eventType); }

  function warning(): SimulationEquipmentMapping {
    return {
      simulationEquipmentId: machineId, deviceId: 'SIM-ESP32-01', persistedEquipmentId: 'persisted',
      persistedCode: 'TREAD-001', state: 'CLEARANCE_WARNING', ownerMemberId: ownerId, partnerMemberId: null,
      presenceDetected: false, presenceChangedAt: clearanceStartedAt, clearanceStartedAt, lastUpdatedAt: clearanceStartedAt, equipmentVersion: 1,
    };
  }

  function response(change: Partial<SimulationEventResponse> = {}): SimulationEventResponse {
    const result = {
      allowed: true, code: 'SENSOR_OBSERVATION_IGNORED', message: 'Test response', equipmentId: machineId,
      equipmentState: 'CLEARANCE_WARNING' as const, simulationSessionId: engine.sessionId(), memberNames: [],
      clearanceSecondsRemaining: 1, clearanceStartedAt, occurredAt: new Date().toISOString(),
      persistedEquipmentId: 'persisted', ownerMemberId: ownerId, partnerMemberId: null, equipmentVersion: 1,
      presenceDetected: false, presenceChangedAt: clearanceStartedAt, ...change,
    };
    return result;
  }
});
