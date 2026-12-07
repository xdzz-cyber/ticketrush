// Scaling: однаковий тест для 1 і 3 інстансів Booking API — шукаємо межу пропускної здатності.
// VUS віртуальних користувачів бронюють без пауз: наступний запит одразу після відповіді,
// тому досягнуті запити/с — це те, що система здатна обробити.
// Спочатку прогрів (JIT .NET, з'єднання), у підсумок "RPS / p95" входить лише фаза вимірювання.
//
// Параметри (env): BASE_URL, INSTANCES=1, EVENT_ID=2, VUS=200, WARMUP=20, DURATION=60 (секунди)
import http from 'k6/http';
import { check, sleep } from 'k6';
import exec from 'k6/execution';
import { Counter, Trend } from 'k6/metrics';
import { textSummary } from 'https://jslib.k6.io/k6-summary/0.0.4/index.js';
import { BASE_URL, resetEvent, reserve } from './lib/common.js';

const INSTANCES = Number(__ENV.INSTANCES || 1);
const EVENT_ID = Number(__ENV.EVENT_ID || 2);
const VUS = Number(__ENV.VUS || 200);
const WARMUP = Number(__ENV.WARMUP || 20);
const DURATION = Number(__ENV.DURATION || 60);

const measuredReservations = new Counter('measured_reservations');
const measuredDuration = new Trend('measured_duration', true);
// Скільки бронювань обробив кожен інстанс (за заголовком X-Instance).
const perInstance = Array.from({ length: INSTANCES }, (_, i) => new Counter(`instance_${i + 1}_reservations`));

export const options = {
  tags: { instances: String(INSTANCES) },
  scenarios: {
    warmup: { executor: 'constant-vus', vus: VUS, duration: `${WARMUP}s`, gracefulStop: '0s' },
    measure: { executor: 'constant-vus', vus: VUS, duration: `${DURATION}s`, startTime: `${WARMUP}s` },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    checks: ['rate>0.99'], // кожна відповідь — 201: жодних 409 і 400
  },
};

export function setup() {
  // Чекаємо, поки Nginx побачить рівно INSTANCES інстансів, інакше порівняння не має сенсу.
  let names = [];
  for (let attempt = 0; attempt < 30; attempt++) {
    const seen = new Set();
    for (let i = 0; i < 60; i++) {
      const res = http.get(`${BASE_URL}/health`, { tags: { name: 'health' } });
      if (res.status === 200) {
        seen.add(res.headers['X-Instance']);
      }
    }
    names = [...seen].sort();
    if (names.length === INSTANCES) {
      break;
    }
    sleep(1);
  }
  if (names.length !== INSTANCES) {
    throw new Error(`Expected ${INSTANCES} Booking API instances, found ${names.length}: ${names.join(', ')}`);
  }
  console.log(`Instances: ${names.join(', ')}`);

  resetEvent(EVENT_ID, 10000000);
  return { names };
}

export default function (data) {
  const res = reserve(EVENT_ID);
  check(res, { 'reserve: 201': (r) => r.status === 201 });

  // У підсумкові цифри не входить прогрів.
  if (exec.scenario.name === 'measure' && res.status === 201) {
    measuredReservations.add(1);
    measuredDuration.add(res.timings.duration);
    const index = data.names.indexOf(res.headers['X-Instance']);
    if (index >= 0) {
      perInstance[index].add(1);
    }
  }
}

export function handleSummary(data) {
  const count = (name) => (data.metrics[name] ? data.metrics[name].values.count : 0);
  const duration = data.metrics.measured_duration;
  const lines = [
    '',
    `=== Scaling, Booking API instances: ${INSTANCES} ===`,
    `Бронювань/с: ${(count('measured_reservations') / DURATION).toFixed(0)}`,
    `p95, мс:     ${duration ? duration.values['p(95)'].toFixed(1) : 'n/a'}`,
    ...perInstance.map((_, i) => `Інстанс ${i + 1}:   ${count(`instance_${i + 1}_reservations`)} бронювань`),
    '',
  ];
  return { stdout: textSummary(data, { indent: ' ' }) + '\n' + lines.join('\n') };
}
