-- GL-MT6000 4.11.5. Read the UCI snapshot without running vendor RPC handlers.
-- Send only the two frames consumed by the corresponding family view.
local mode = os.getenv("FLINTBOX_FAMILY_SOURCE")
local cursor = assert(require("uci").cursor())
local json = require("cjson.safe")
local function data(package)
    local sections = assert(cursor:get_all(package))
    assert(next(assert(cursor:changes(package))) == nil, "pending UCI changes")
    assert(type(sections) == "table" and next(sections))
    for key, row in pairs(sections) do
        assert(type(row) == "table" and row[".name"] == key and type(row[".type"]) == "string")
    end
    return sections
end

local function quote(s)
    assert(type(s) == "string" and #s > 0 and #s <= 256 and not s:find("%c"))
    return assert(json.encode(s))
end

local function flag(s)
    assert(s == "0" or s == "1")
    return s == "1" and "true" or "false"
end

-- Lua CJSON 2.1 encodes an empty Lua table as {}, even for arrays.
local function array(parts)
    return "[" .. table.concat(parts, ",") .. "]"
end

local function labels(values)
    local out = {}
    if type(values) == "string" then values = {values} end
    assert(type(values) == "table" and #values <= 256)
    for i, value in ipairs(values) do out[i] = quote(value) end
    return array(out)
end

local function emit(config, other)
    assert(#config <= 131072 and #other <= 131072)
    print(config)
    print(other)
end

assert(mode == "profiles")
local rows = data("parental_control_v2")
local categories = {}
for key, row in pairs(data("parental_control_apps")) do
    if row[".type"] == "category" then
        assert(row.category and #row.category > 0)
        categories[#categories+1] = quote(key)
    end
end
assert(#categories > 0 and #categories <= 256)
table.sort(categories)

local function time(s)
    assert(type(s) == "string")
    local value = s:match("^(%d%d:%d%d):00$") or s:match("^(%d%d:%d%d)$")
    return quote(value)
end

local schedules, ids = {}, {}
for key, row in pairs(rows) do
    local kind = row[".type"]
    if kind == "group" then
        ids[#ids+1] = key
    elseif kind == "schedule" then
        local parent = row.group
        assert(rows[parent] and rows[parent][".type"] == "group")
        local windows = schedules[parent] or {}
        assert(#windows < 7 and type(row.week) == "string" and row.week:match("^[0-7]$"))
        windows[#windows+1] = '{"week":' .. row.week .. ',"enabled":' .. flag(row.enabled)
            .. ',"begin":' .. time(row.begin) .. ',"end":' .. time(row["end"]) .. '}'
        schedules[parent] = windows
    else
        assert(kind == "rule" or (kind == "global" and key == "global"))
    end
end

assert(#ids <= 10)
table.sort(ids)
local profiles = {}
for i, key in ipairs(ids) do
    local g = rows[key]
    local target = g.target_type or "device"
    assert(target == "device" or target == "group")
    local grouped = target == "group"
    local windows = schedules[key] or {}
    local scheduled = flag(g.schedules_enabled)
    assert(scheduled == "false" or #windows > 0)
    local days = g.schedules_days
    if not days and #windows == 0 then days = "everyday" end
    profiles[i] = '{"name":' .. quote(g.name) .. ',"enabled":' .. flag(g.enabled)
        .. ',"groupTarget":' .. tostring(grouped)
        .. ',"macs":' .. (grouped and "[]" or labels(g.macs or {}))
        .. ',"category":' .. labels(g.category or {})
        .. ',"schedules_enabled":' .. scheduled .. ',"schedules_days":' .. quote(days)
        .. ',"schedules":' .. array(windows) .. '}'
end
emit('{"enable":' .. flag(global(rows).enable) .. ',"groups":' .. array(profiles) .. '}', array(categories))

