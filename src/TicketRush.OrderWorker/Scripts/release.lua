-- Повертає в продаж місця з прострочених броней. Конкурує з confirm.lua у Booking API:
-- виграє той, хто першим зробив ZREM члена з holds:expiring. Скрипт виконується атомарно,
-- тому місце не може бути одночасно і підтверджене, і повернуте.
--
-- KEYS[1] holds:expiring
-- ARGV[1] now (unix ms)     ARGV[2] скільки броней обробити за раз
--
-- Повертає кількість звільнених місць.

local expired = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', ARGV[1], 'LIMIT', 0, ARGV[2])
local released = 0

for _, member in ipairs(expired) do
  if redis.call('ZREM', KEYS[1], member) == 1 then
    -- member = "{eventId}:{reservationId}"
    local eventId = string.match(member, '^([^:]+):')
    redis.call('INCR', 'event:' .. eventId .. ':stock')
    released = released + 1
  end
end

return released
