-- Protocol v1 shared by the SSH adapter and its isolated stand.
-- Approved providers export snapshot(target) and compare_and_write(target, revision, value, now, guard).
-- A provider must atomically recheck policy dependencies at commit and independently observe effect.
local json = require("cjson.safe")
local kind = os.getenv("FLINTBOX_FAMILY_KIND")
local target = assert(os.getenv("FLINTBOX_FAMILY_TARGET"))
local requested = assert(os.getenv("FLINTBOX_FAMILY_REVISION"))
local now = assert(tonumber(os.getenv("FLINTBOX_FAMILY_AT")))
local guard_state = os.getenv("FLINTBOX_FAMILY_GUARD_STATE")
assert(kind == "profile")
local writable = os.getenv("FLINTBOX_FAMILY_WRITE_ALLOWED") == "1"
local null = json.null

local function key(s)
    return type(s) == "string" and #s <= 64 and s:match("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$") ~= nil
end

local function label(s, limit)
    return type(s) == "string" and #s > 0 and #s <= limit and s:find("%S") and not s:find("%c")
end

local function rev(s)
    return type(s) == "string" and #s == 64 and s:match("^[a-f0-9]+$") ~= nil
end

local function external_revision(internal)
    if not writable then return internal end
    assert(rev(internal) and rev(guard_state))
    local pipe = assert(io.popen("printf '%s\\n' '" .. internal .. "' '" .. guard_state .. "' | sha256sum"))
    local line = pipe:read(80)
    local ok = pipe:close()
    local hash = line and line:match("^([a-f0-9]+) +%-\n$")
    assert(ok and rev(hash))
    return hash
end

local function schedule(s)
    if type(s) ~= "string" or #s > 83 then return false end
    local day = -1
    local parsed = {}
    for window in s:gmatch("[^,]+") do
        local d, sh, sm, eh, em = window:match("^([0-6]):(%d%d)(%d%d)-(%d%d)(%d%d)$")
        if not d or tonumber(d) <= day or tonumber(sh) > 23 or tonumber(sm) > 59 or
            tonumber(eh) > 23 or tonumber(em) > 59 or sh == eh and sm == em then return false end
        day = tonumber(d)
        parsed[#parsed + 1] = window
    end
    return table.concat(parsed, ",") == s
end

local function value(raw)
    assert(type(raw) == "table")
    for k in pairs(raw) do assert(k == "name" or k == "category" or k == "schedule") end
    local name, category, slots = raw.name, raw.category, raw.schedule
    if name == null then name = nil end
    if category == null then category = nil end
    if slots == null then slots = nil end
    if name == nil then assert(category == nil and slots == nil)
    else assert(label(name, 256) and (category == nil or key(category)) and schedule(slots)) end
    return {name = name or null, category = category or null, schedule = slots or null}
end

local function array(items, max, check)
    assert(type(items) == "table" and #items <= max)
    local ids, encoded, count = {}, {}, 0
    for i, item in pairs(items) do
        assert(type(i) == "number" and i >= 1 and i <= #items and i == math.floor(i))
        local id = assert(check(item))
        assert(not ids[id])
        ids[id], encoded[i], count = true, assert(json.encode(item)), count + 1
    end
    assert(count == #items)
    return ids, "[" .. table.concat(encoded, ",") .. "]"
end

assert(target:match("^[0-9A-F][0-9A-F]:[0-9A-F][0-9A-F]:[0-9A-F][0-9A-F]:[0-9A-F][0-9A-F]:[0-9A-F][0-9A-F]:[0-9A-F][0-9A-F]$") and
    tonumber(target:sub(1,2), 16) % 2 == 0 and target ~= "00:00:00:00:00:00")


local provider = assert(dofile(assert(os.getenv("FLINTBOX_FAMILY_BACKEND"))))
assert(provider.schema == 1 and provider.kind == kind and
    type(provider.snapshot) == "function" and type(provider.compare_and_write) == "function")
local snapshot = assert(provider.snapshot(target))
assert(rev(snapshot.revision) and type(snapshot.writable) == "boolean" and type(snapshot.effective) == "boolean")
local current = value(snapshot.value)
local out = {schema = 1, kind = kind, target = target, revision = external_revision(snapshot.revision),
    writable = writable and snapshot.writable and math.abs(os.time() - now) <= 15,
    effective = snapshot.effective, value = current}
local catalog, list = array(snapshot.categories, 256, function(item) return key(item) and item end)
assert(snapshot.acl == "allowed" or snapshot.acl == "denied" or snapshot.acl == "unknown")
assert(current.category == null or catalog[current.category])
out.acl = snapshot.acl
local clock = snapshot.clock or null
assert(clock == null or label(clock, 40))
out.clock = clock
out.writable = out.writable and out.acl ~= "unknown" and out.clock ~= null
if requested == "read" then
    local encoded = assert(json.encode(out))
    assert(encoded:sub(-1) == "}" and #encoded + #list < 131000)
    print(encoded:sub(1, -2) .. ',"categories":' .. list .. '}')
    return
end

local function reply(status)
    print("FBX_FAMILY " .. status)
end

assert(rev(requested))
if not out.writable or not out.effective then reply("forbidden"); return end
if requested ~= out.revision then reply("conflict"); return end
local raw = assert(os.getenv("FLINTBOX_FAMILY_VALUE"))
assert(#raw > 0 and #raw <= 1536)
local candidate = value(assert(json.decode(raw)))
if candidate.category ~= null and not catalog[candidate.category] then
    reply("conflict")
    return
end
if candidate.name ~= null and candidate.category == null and candidate.schedule == "" then
    reply("forbidden")
    return
end
local function guard()
    local source = os.getenv("FLINTBOX_FAMILY_COMMIT_GUARD")
    if not source or source == "" or math.abs(os.time() - now) > 15 then return false end
    local command = "/bin/sh -c '" .. source:gsub("'", "'\"'\"'") .. "' family-guard --locked"
    local success = os.execute("actual=$(" .. command .. ") && [ \"$actual\" = '" .. guard_state .. "' ]")
    return success == true or success == 0
end
if not guard() then reply("forbidden"); return end
local result = provider.compare_and_write(target, snapshot.revision, candidate, now, guard)
assert(result == "accepted" or result == "conflict" or result == "forbidden")
reply(result)
