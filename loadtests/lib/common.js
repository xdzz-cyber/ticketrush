// Спільне для всіх сценаріїв k6.
import http from 'k6/http';
import { uuidv4 } from 'https://jslib.k6.io/k6-utils/1.4.0/index.js';

export const BASE_URL = __ENV.BASE_URL || 'http://localhost:8080';
export const jsonHeaders = { 'Content-Type': 'application/json' };

// Скидає залишок місць події перед тестом (потрібно Admin__Enabled=true).
export function resetEvent(eventId, capacity) {
  const res = http.post(`${BASE_URL}/admin/events/${eventId}/reset`, JSON.stringify({ capacity }), {
    headers: jsonHeaders,
  });
  if (res.status !== 204) {
    throw new Error(`Reset failed: ${res.status} ${res.body}`);
  }
}

// Одне бронювання з новим Idempotency-Key.
export function reserve(eventId) {
  return http.post(
    `${BASE_URL}/events/${eventId}/reservations`,
    JSON.stringify({ userId: `vu-${__VU}-${__ITER}` }),
    { headers: { ...jsonHeaders, 'Idempotency-Key': uuidv4() }, tags: { name: 'reserve' } },
  );
}
