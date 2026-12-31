-- Untrusted service responses stay on the router. Output only fields used by the WPF views.
local mode = os.getenv("FLINTBOX_FAMILY_FIELD")
local json = require("cjson.safe")
if json.decode_max_depth then json.decode_max_depth(20) end
local wire = io.read(131073)
if not wire or #wire > 131072 then os.exit(1) end
local root = assert(json.decode(wire))
local empty = {}

-- Older cjson builds collapse empty arrays and objects. Decode a second copy
-- with a sentinel in each literal empty array, skipping JSON strings.
local function markEmptyArrays()
  local parts, offset, first = {}, 1, 1
  while true do
    local pos = wire:find('[%["]', offset)
    if not pos then break end
    offset = pos + 1
    if wire:sub(pos, pos) == '"' then
      repeat
        local quote = assert(wire:find('["\\]', offset))
        offset = quote + 1
        if wire:sub(quote, quote) == '"' then break end
        offset = offset + 1
      until false
    else
      local close = wire:find('%S', offset)
      if close and wire:sub(close, close) == ']' then
        parts[#parts + 1] = wire:sub(first, pos - 1)
        parts[#parts + 1] = "[true]"
        offset, first = close + 1, close + 1
      end
    end
  end
  if #parts == 0 then return end
  parts[#parts + 1] = wire:sub(first)
  local function compare(a, b)
    if type(a) ~= "table" or type(b) ~= "table" then return end
    if next(a) == nil and b[1] == true then empty[a] = true end
    for key, child in pairs(a) do compare(child, b[key]) end
  end
  compare(root, assert(json.decode(table.concat(parts))))
end
if json.decode_array_with_array_mt and json.array_mt then
  json.decode_array_with_array_mt(true)
  root = assert(json.decode(wire))
else
  markEmptyArrays()
end

local function encode(value)
  return assert(json.encode(value))
end

local function list(value, limit, project, omitEmpty)
  assert(type(value) == "table")
  local last = #value
  assert(last <= limit)
  if json.array_mt and json.decode_array_with_array_mt then
    assert(getmetatable(value) == json.array_mt)
  else
    assert(last ~= 0 or empty[value])
    for key in pairs(value) do assert(type(key) == "number" and key >= 1 and key <= last and key % 1 == 0) end
  end
  local result = {}
  for i = 1, last do
    local item = project(value[i])
    if item ~= nil or not omitEmpty then result[#result + 1] = assert(item) end
  end
  return "[" .. table.concat(result, ",") .. "]", last
end

local function scalar(value, kind)
  assert(type(value) == kind)
  if kind == "number" then
    assert(value >= 0 and value <= 9007199254740991 and value % 1 == 0)
    return string.format("%.0f", value)
  end
  if kind == "string" then assert(#value > 0 and #value <= 1024 and not value:find("%c")) end
  return encode(value)
end

local function label(value) return scalar(value, "string") end
local function count(value) return scalar(value, "number") end
local function flag(value) return scalar(value, "boolean") end
local function object(...)
  local parts = {...}
  return "{" .. table.concat(parts, ",") .. "}"
end
local function field(key, value)
  return encode(key) .. ":" .. value
end

assert(type(root) == "table" and root.err_msg == nil and (root.err_code == nil or root.err_code == 0))
local result
if mode == "profiles" then
  local groups = list(root.groups, 10, function(g)
    return object(field("name", label(g.name)), field("enabled", flag(g.enabled)),
      field("macs", list(g.macs, 256, label)), field("category", list(g.category, 256, label)),
      field("schedules_enabled", flag(g.schedules_enabled)), field("schedules_days", label(g.schedules_days)),
      field("schedules", list(g.schedules, 7, function(w)
        return object(field("week", count(w.week)), field("enabled", flag(w.enabled)),
          field("begin", label(w.begin)), field("end", label(w["end"])))
      end)))
  end)
  result = object(field("enable", flag(root.enable)), field("groups", groups))
elseif mode == "categories" then
  result = list(root, 256, function(c)
    local _, size = list(c.apps, 4096, function(item) assert(type(item) == "table"); return "null" end)
    if size == 0 then return label(c.category_name) end
  end, true)
elseif mode == "agh-version" then
  result = label(root.version)
elseif mode == "agh-config" then
  assert(root.enabled == true and type(root.interval) == "number" and root.interval > 0)
  result = object(field("intervalMs", count(root.interval)))
elseif mode == "agh-period" then
  result = count(root.interval)
elseif mode == "agh-totals" or mode == "agh-rankings" then
  local fields = {
    field("time_units", label(root.time_units)), field("num_dns_queries", count(root.num_dns_queries)),
    field("num_blocked_filtering", count(root.num_blocked_filtering)),
    field("dns_queries", list(root.dns_queries, 4096, count))
  }
  if mode == "agh-rankings" then
    for _, key in ipairs({"top_queried_domains", "top_clients", "top_blocked_domains"}) do
      local rows = list(root[key], 2048, function(row)
        assert(type(row) == "table")
        local name, hits = next(row)
        assert(name and next(row, name) == nil)
        return object(label(name) .. ":" .. count(hits))
      end)
      fields[#fields + 1] = field(key, rows)
    end
  end
  result = "{" .. table.concat(fields, ",") .. "}"
end
if not result or #result > 131072 then os.exit(1) end
print(result)
