// Load: робота під типовим навантаженням кілька хвилин поспіль.
// Кожна ітерація — один "покупець": інколи дивиться каталог, бронює місце, частина підтверджує.
// Перевіряє: ≥ 500 бронювань/с, p95 бронювання, частку помилок.
//
// Параметри (env): BASE_URL, EVENT_ID=2, RATE=600, DURATION=3m, BROWSE_RATIO=0.3, CONFIRM_RATIO=0.3
//
// TODO(Астахов): внести результати load-тесту (RPS, p95, частка помилок) у таблицю "Результати" в README — рядки load заповнені з results/load.html.
import http from 'k6/http';
import { check } from 'k6';
import { Counter } from 'k6/metrics';
import { BASE_URL, resetEvent, reserve } from './lib/common.js';

const EVENT_ID = Number(__ENV.EVENT_ID || 2);
const RATE = Number(__ENV.RATE || 600); // покупців (= бронювань) за секунду, із запасом над ціллю 500
const DURATION = __ENV.DURATION || '3m';
const BROWSE_RATIO = Number(__ENV.BROWSE_RATIO || 0.3);
const CONFIRM_RATIO = Number(__ENV.CONFIRM_RATIO || 0.3);

const reservationsOk = new Counter('reservations_ok');
const reservationsSoldOut = new Counter('reservations_sold_out');
const confirmationsOk = new Counter('confirmations_ok');

export const options = {
  scenarios: {
    typical: {
      executor: 'constant-arrival-rate',
      rate: RATE,
      timeUnit: '1s',
      duration: DURATION,
      preAllocatedVUs: 100,
      maxVUs: 1000,
    },
  },
  thresholds: {
    'http_req_duration{name:reserve}': ['p(95)<300'],
    http_req_failed: ['rate<0.01'],
    reservations_ok: ['rate>=500'],
    reservations_sold_out: ['count==0'], // інакше тест міряв би відповіді 409, а не бронювання
    checks: ['rate>0.99'],
  },
};

export function setup() {
  // Місць більше, ніж буде бронювань за весь тест.
  resetEvent(EVENT_ID, 1000000);
}

export default function () {
  if (Math.random() < BROWSE_RATIO) {
    const list = http.get(`${BASE_URL}/events`, { tags: { name: 'events' } });
    check(list, { 'events: 200': (r) => r.status === 200 });
  }

  const res = reserve(EVENT_ID);
  if (res.status === 409) {
    reservationsSoldOut.add(1);
  }
  if (!check(res, { 'reserve: 201': (r) => r.status === 201 })) {
    return;
  }
  reservationsOk.add(1);

  if (Math.random() < CONFIRM_RATIO) {
    const confirm = http.post(`${BASE_URL}/reservations/${res.json('reservationId')}/confirm`, null, {
      tags: { name: 'confirm' },
    });
    if (check(confirm, { 'confirm: 202': (r) => r.status === 202 })) {
      confirmationsOk.add(1);
    }
  }
}
