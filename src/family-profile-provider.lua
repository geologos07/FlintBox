-- Protocol v1 provider for an explicitly qualified IPv4 nftables installation.
-- Uses independent per-client, deny-only tables. Configuration is read from the live tables.
local json = require("cjson.safe")
local provider = {schema = 1, kind = "profile"}
local root = "/etc/flintbox-family"
local acl_file = "/etc/nftables.d/91-flintbox-clients.nft"
local days = {"Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"}

local function command(shell, limit, empty)
    -- Flint's Lua 5.1 reports true from pclose even for a failed command.
    local pipe = assert(io.popen(shell .. " && echo FBX_OK"))
    local result = pipe:read(limit + 8)
    local ok = pipe:close()
    local output = result and result:match("^(.*)FBX_OK\n$")
    assert(ok and output and #output <= limit and (empty or #output > 0))
    return output
end

local function private_file(path, limit)
    local meta = command("ls -ldn " .. path, 512)
    local mode, links, owner = meta:match("^(%S+) +(%d+) +(%d+) +")
    assert(mode == "-rw-------" and links == "1" and owner == "0")
    local file = assert(io.open(path, "rb"))
    local data = file:read(limit + 1)
    file:close()
    assert(data and #data <= limit and not data:find("%z"))
    return data
end

local function sha256(data)
    assert(#data <= 65536 and not data:find("%z"))
    local quoted = "'" .. data:gsub("'", "'\"'\"'") .. "'"
    local digest = command("printf '%s' " .. quoted .. " | sha256sum", 80):match("^([a-f0-9]+) ")
    assert(digest and #digest == 64)
    return digest
end

local function ip_number(value)
    if type(value) ~= "string" then return nil end
    local a, b, c, d = value:match("^(%d+)%.(%d+)%.(%d+)%.(%d+)$")
    if not a then return nil end
    local number = 0
    for _, octet in ipairs({a, b, c, d}) do
        local n = tonumber(octet)
        if n > 255 or tostring(n) ~= octet then return nil end
        number = number * 256 + n
    end
    return number
end

local function network(value)
    if type(value) ~= "string" then return nil end
    local address, length = value:match("^([^/]+)/(%d+)$")
    local address_number, bits = ip_number(address), tonumber(length)
    if not address_number or not bits or bits < 1 or bits > 32 or tostring(bits) ~= length then return nil end
    return address_number % 2^(32 - bits) == 0 and {addr = address, len = bits, base = address_number} or nil
end

local function match(left, op, right)
    return {match = {left = left, op = op, right = right}}
end

local function meta(key) return {meta = {key = key}} end
local function payload(proto, field) return {payload = {protocol = proto, field = field}} end
local function prefix(net) return net.len == 32 and net.addr or {prefix = {addr = net.addr, len = net.len}} end

-- The stock nojson build cannot print JSON, and this kernel has no nft_fib.
-- Only this specific capability error selects the pinned text representation.
local function text_mode()
    local pipe = assert(io.popen("nft -j list tables 2>&1"))
    local result = pipe:read(16385)
    local ok = pipe:close()
    if result == "JSON support not compiled-in\n" then return true end
    assert(ok and result and #result <= 16384 and assert(json.decode(result)).nftables)
    return false
end

local function local_destinations(router)
    local rows = command("ip -4 route show table local", 16384)
    local found, list = {}, {}
    for line in rows:gmatch("[^\n]+") do
        local kind, dest = line:match("^(%a+) ([0-9./]+) ")
        assert((kind == "local" or kind == "broadcast") and (ip_number(dest) or network(dest)))
        if not found[dest] then
            found[dest], list[#list + 1] = true, dest
        end
    end
    assert(found[router] and #list <= 128)
    table.sort(list)
    return list
end

local function site()
    local bytes = private_file(root .. "/profile-site.json", 32768)
    local s = assert(json.decode(bytes))
    local lan = assert(network(s.lan))
    local addr = assert(ip_number(s.router))
    assert(s.schema == 1 and lan.len <= 30 and addr > lan.base and addr < lan.base + 2^(32 - lan.len) - 1)
    assert(type(s.timezone) == "string" and s.timezone:match("^[A-Za-z]+[-+]?%d%d?$") and #s.timezone <= 20)
    assert(type(s.catalog) == "table" and type(s.aclFileSha256) == "string" and type(s.aclChainSha256) == "string")
    local keys = {}
    for name, destinations in pairs(s.catalog) do
        assert(type(name) == "string" and name:match("^[A-Za-z0-9][A-Za-z0-9_.-]*$") and #name <= 64)
        assert(type(destinations) == "table" and #destinations > 0 and #destinations <= 32)
        local seen, count = {}, 0
        for i, cidr in pairs(destinations) do
            assert(type(i) == "number" and i >= 1 and i <= #destinations and i == math.floor(i) and not seen[cidr])
            assert(network(cidr))
            seen[cidr], count = true, count + 1
        end
        assert(count == #destinations)
        keys[#keys + 1] = name
    end
    assert(#keys <= 256)
    table.sort(keys)
    local function uci(field)
        return command("uci -q get '" .. field .. "' 2>/dev/null", 128, true):match("^(.-)\n$")
    end
    assert(uci("network.lan.device") == "br-lan" and uci("network.lan.ipaddr") == s.router and
        uci("glipv6.globals.enabled") == "0" and uci("firewall.@defaults[0].flow_offloading") == "0" and
        uci("firewall.@defaults[0].flow_offloading_hw") == "0")
    for _, package in ipairs({"network", "firewall", "glipv6"}) do
        assert(command("uci -q changes " .. package, 4096, true) == "")
    end
    local address = command("ip -4 -o addr show dev br-lan scope global", 2048)
    assert(address:match("^[^\n]+ inet ([0-9./]+) [^\n]+\n$") == s.router .. "/" .. lan.len)
    assert(command("ip -6 route show table all default", 2048, true) == "")
    s.text = text_mode()
    assert(command("cat /etc/TZ", 128) == s.timezone .. "\n")
    local acl = command("cat " .. acl_file, 57344)
    local acl_chain, verified_chain
    if s.text then
        local empty = command("nft list flowtables", 16384)
        assert(empty:find("table inet fw4 {", 1, true) and
            empty:gsub("table %w+ [%w_.%-]+ %{%s*%}", ""):match("^%s*$"))
        s.destinations = local_destinations(s.router)
        acl_chain = command("TZ=UTC nft -s -nn -y list chain inet fw4 flintbox_client_ingress", 57344)
        verified_chain = acl_chain:gsub("%s+", " "):match("^table inet fw4 { chain flintbox_client_ingress { " ..
            "type filter hook prerouting priority %-151; policy accept; [^{}]*} } $")
    else
        for _, row in ipairs(assert(json.decode(command("nft -j list flowtables", 16384))).nftables) do
            assert(row.metainfo and not row.flowtable)
        end
        acl_chain = command("nft -j -s list chain inet fw4 flintbox_client_ingress", 57344)
        for _, row in ipairs(assert(json.decode(acl_chain)).nftables) do
            if row.chain then
                local c = row.chain
                assert(not verified_chain and c.family == "inet" and c.table == "fw4" and c.name == "flintbox_client_ingress" and
                    c.hook == "prerouting" and c.prio == -151 and c.policy == "accept")
                verified_chain = true
            end
        end
    end
    assert(verified_chain and sha256(acl) == s.aclFileSha256 and sha256(acl_chain) == s.aclChainSha256)
    local allow = assert(acl:match("^# FlintBox clients 1\n# LAN " .. s.lan:gsub("%.", "%%.") .. "\n# allow%-only (%a+)\n"))
    assert(allow == "yes" or allow == "no")
    s.keys, s.sha, s.allowOnly, s.acl = keys, sha256(bytes), allow == "yes", acl
    if s.text then s.sha = sha256(s.sha .. "\n" .. table.concat(s.destinations, "\n")) end
    return s
end

local function identity(target, s)
    local selected, by_ip = {}, {}
    local rows = command("ip -4 neighbour show dev br-lan", 16384, true)
    for line in rows:gmatch("[^\n]+") do
        local ip, mac, status = line:match("^(%d+%.%d+%.%d+%.%d+) +lladdr +([%x:]+) +(.-)%s*$")
        if ip and mac then
            by_ip[ip] = (by_ip[ip] or 0) + 1
            if mac:upper() == target then selected[#selected + 1] = {ip = ip, status = status} end
        end
    end
    if #selected ~= 1 or selected[1].status ~= "REACHABLE" or by_ip[selected[1].ip] ~= 1 then return nil end
    local ip, lan = ip_number(selected[1].ip), network(s.lan)
    if not ip or ip <= lan.base or ip >= lan.base + 2^(32 - lan.len) - 1 or selected[1].ip == s.router then return nil end
    return selected[1].ip
end

local function clock(timezone)
    local now = os.time()
    local fields = {}
    local csv = command("chronyc -n -c tracking", 2048)
    for field in csv:gmatch("[^,\r\n]+") do fields[#fields + 1] = field end
    local stratum, updated, delta, dispersion = tonumber(fields[3]), tonumber(fields[4]), tonumber(fields[5]), tonumber(fields[12])
    if #fields ~= 14 or not fields[2] or fields[2] == "0.0.0.0" or fields[14] ~= "Normal" or not stratum or
        stratum < 1 or stratum > 15 or not updated or now - updated < -2 or now - updated > 900 or
        not delta or math.abs(delta) > 2 or not dispersion or dispersion < 0 or dispersion > 2 then return nil end
    local stamp, sign, hour, minute = command("TZ=" .. timezone .. " date +%Y-%m-%dT%H:%M:%S%z", 50):match("^(%d%d%d%d%-%d%d%-%d%dT%d%d:%d%d:%d%d)([+-])(%d%d)(%d%d)\n$")
    if not stamp or tonumber(hour) > 14 or tonumber(minute) > 59 then return nil end
    return stamp .. sign .. hour .. ":" .. minute, (sign == "-" and -1 or 1) * (tonumber(hour)*60 + tonumber(minute))
end

local function acl_for(target, s)
    local selected
    for line in s.acl:gmatch("[^\n]+") do
        if line:sub(1, 9) == "# client " then
            local mac, access = line:match("^# client ([A-Fa-f0-9:]+) %S+ (%a+) %d+ %d+$")
            if not mac or #mac ~= 17 or (access ~= "block" and access ~= "allow" and access ~= "normal") then return "unknown" end
            if mac:upper() == target then
                if selected then return "unknown" end
                selected = access
            end
        end
    end
    return (selected == "block" or s.allowOnly and selected ~= "allow") and "denied" or "allowed"
end

local function seconds(minute, adjustment)
    local total = minute * 60 + adjustment
    return string.format("%02d:%02d:%02d", math.floor(total / 3600), math.floor(total / 60) % 60, total % 60)
end

local function rules_for(mac, value, s, offset)
    local rules = {}
    if not value.name then return rules end
    local lan = assert(network(s.lan))
    local basic = 'iifname "br-lan" ether saddr ' .. mac:lower() .. ' ip daddr != ' .. s.lan
    if not s.text then basic = basic .. ' fib daddr type != local' end
    local function append(text, matches)
        local expressions = {match(meta("iifname"), "==", "br-lan"), match(payload("ether", "saddr"), "==", mac:lower()),
            match(payload("ip", "daddr"), "!=", prefix(lan)), match({fib = {result = "type", flags = {"daddr"}}}, "!=", "local")}
        for _, expr in ipairs(matches) do expressions[#expressions + 1] = expr end
        expressions[#expressions + 1] = {drop = json.null}
        rules[#rules + 1] = {text = basic .. " " .. text .. " drop", expressions = expressions}
    end
    if value.category then
        for _, address in ipairs(assert(s.catalog[value.category])) do
            append("ip daddr " .. address, {match(payload("ip", "daddr"), "==", prefix(assert(network(address))))})
        end
    end
    local canonical = {}
    for interval in assert(value.schedule):gmatch("[^,]+") do
        local day, sh, sm, eh, em = interval:match("^([0-6]):(%d%d)(%d%d)-(%d%d)(%d%d)$")
        assert(day and tonumber(sh) < 24 and tonumber(sm) < 60 and tonumber(eh) < 24 and tonumber(em) < 60)
        local first, last = tonumber(sh)*60 + tonumber(sm), tonumber(eh)*60 + tonumber(em)
        assert(first ~= last and (#canonical == 0 or interval > canonical[#canonical]))
        canonical[#canonical + 1] = interval
        first, last = tonumber(day)*1440 + first - offset, tonumber(day)*1440 + last - offset
        if last < first then last = last + 1440 end
        while first < last do
            local utc_day = math.floor(first / 1440)
            local boundary = math.min(last, (utc_day + 1) * 1440)
            local low, high = seconds(first - utc_day*1440, 0), seconds(boundary - utc_day*1440, -1)
            local printed_low = low:sub(-3) == ":00" and low:sub(1, 5) or low
            append(string.format('meta day %d meta hour "%s"-"%s"', utc_day % 7, low, high),
                {match(meta("day"), "==", days[utc_day % 7 + 1]), match(meta("hour"), "==", {range = {printed_low, high}})})
            first = boundary
        end
    end
    assert(#canonical <= 7 and table.concat(canonical, ",") == value.schedule and #rules > 0)
    if s.text then
        local guarded = {}
        for _, destination in ipairs(s.destinations) do
            guarded[#guarded + 1] = {text = "ip daddr " .. destination .. " return"}
        end
        for _, rule in ipairs(rules) do guarded[#guarded + 1] = rule end
        return guarded
    end
    return rules
end

local function equal(a, b)
    if type(a) ~= "table" or type(b) ~= "table" then return a == b end
    for key, value in pairs(a) do if not equal(value, b[key]) then return false end end
    for key in pairs(b) do if a[key] == nil then return false end end
    return true
end

local function hex(s) return (s:gsub(".", function(c) return string.format("%02x", c:byte()) end)) end

local function metadata(value)
    local bytes = hex(assert(json.encode({name = value.name, category = value.category, schedule = value.schedule})))
    local chains = {}
    for position = 1, #bytes, 80 do
        chains[#chains + 1] = string.format("fb_data_%02d_%s", #chains + 1, bytes:sub(position,position + 79))
    end
    return chains
end

local function table_exists(name, text)
    if text then
        local tables = command("nft list tables", 16384)
        local present, fw4 = false, false
        for line in tables:gmatch("[^\n]+") do
            assert(line:match("^table %w+ [%w_.%-]+$"))
            if line == "table inet fw4" then fw4 = true end
            if line == "table inet " .. name then present = true end
        end
        assert(fw4)
        return present
    end
    local response = assert(json.decode(command("nft -j list tables", 16384)))
    for _, row in ipairs(assert(response.nftables)) do
        if row.table and row.table.family == "inet" and row.table.name == name then return true end
    end
    return false
end

local function live(name, target, s, offset)
    if not table_exists(name, s.text) then return {}, "absent" end
    local bytes = command((s.text and "TZ=UTC nft -s -nn -y" or "TZ=UTC nft -j -s") .. " list table inet " .. name, 65536)
    local chain, data, expressions = false, {}, {}
    if s.text then
        local lines = bytes:gmatch("[^\n]+")
        local function next_line() return (assert(lines()):match("^%s*(.-)%s*$")) end
        assert(next_line() == "table inet " .. name .. " {" and next_line() == "chain deny {")
        assert(next_line() == "type filter hook prerouting priority -149; policy accept;")
        chain = true
        local line = next_line()
        while line ~= "}" do
            expressions[#expressions + 1] = line
            line = next_line()
        end
        line = next_line()
        while line ~= "}" do
            local index, encoded = line:match("^chain fb_data_(%d%d)_([a-f0-9]+) {$")
            assert(index and tonumber(index) == #data + 1 and #encoded <= 80 and #encoded % 2 == 0)
            data[#data + 1] = encoded
            assert(next_line() == "}")
            line = next_line()
        end
        assert(not lines())
    else
        local rows = assert(json.decode(bytes)).nftables
        for _, row in ipairs(rows) do
            if row.chain then
                local c = row.chain
                assert(c.family == "inet" and c.table == name)
                if c.name == "deny" then
                    assert(not chain and c.type == "filter" and c.hook == "prerouting" and c.prio == -149 and c.policy == "accept")
                    chain = true
                else
                    local index, encoded = c.name:match("^fb_data_(%d%d)_([a-f0-9]+)$")
                    assert(index and tonumber(index) == #data + 1 and #encoded <= 80 and #encoded % 2 == 0 and not c.hook)
                    data[#data + 1] = encoded
                end
            elseif row.rule then
                local r = row.rule
                assert(r.family == "inet" and r.table == name and r.chain == "deny")
                expressions[#expressions + 1] = r.expr
            else assert(row.metainfo or row.table and row.table.family == "inet" and row.table.name == name) end
        end
    end
    assert(chain and #data > 0 and #data <= 30 and offset)
    local value = assert(json.decode((table.concat(data):gsub("(..)", function(pair) return string.char(tonumber(pair, 16)) end))))
    assert(type(value.name) == "string" and #value.name > 0 and #value.name <= 256 and not value.name:find("%c"))
    local rules = rules_for(target, value, s, offset)
    assert(#expressions == #rules)
    for i, rule in ipairs(rules) do
        local expected = rule.expressions
        if s.text then
            expected = rule.text:gsub('/32 ', ' '):gsub('meta hour "(%d%d:%d%d):00"', 'meta hour "%1"')
        end
        assert(equal(expressions[i], expected), "live family rules differ from profile")
    end
    return value, sha256(bytes)
end

local function inspect(target)
    local s = site()
    local router_clock, offset = clock(s.timezone)
    local addr, acl = identity(target, s), acl_for(target, s)
    local name = "flintbox_family_" .. target:lower():gsub(":", "")
    local value, table_state = live(name, target, s, offset)
    local state = {revision = sha256(table.concat({s.sha, table_state, addr or "unknown", acl, tostring(offset)}, "\n")),
        value = value, effective = true, writable = addr ~= nil and acl ~= "unknown" and router_clock ~= nil,
        categories = s.keys, acl = acl, clock = router_clock}
    return state, s, name, table_state, offset
end

function provider.snapshot(target)
    return (inspect(target))
end

function provider.compare_and_write(target, expected, raw, now, guard)
    local state, site_config, name, before, offset = inspect(target)
    if state.revision ~= expected then return "conflict" end
    if not state.writable or math.abs(os.time() - now) > 15 then return "forbidden" end
    local value = {}
    for _, key in ipairs({"name", "category", "schedule"}) do if raw[key] ~= json.null then value[key] = raw[key] end end
    local commands = {}
    if before ~= "absent" then commands[#commands + 1] = "delete table inet " .. name end
    if value.name then
        commands[#commands + 1] = "create table inet " .. name
        commands[#commands + 1] = "add chain inet " .. name .. " deny { type filter hook prerouting priority -149; policy accept; }"
        for _, chain in ipairs(metadata(value)) do commands[#commands + 1] = "add chain inet " .. name .. " " .. chain end
        for _, rule in ipairs(rules_for(target, value, site_config, offset)) do
            commands[#commands + 1] = "add rule inet " .. name .. " deny " .. rule.text
        end
    end
    if #commands == 0 then return "conflict" end
    local batch = table.concat(commands, "\n") .. "\n"
    local function submit(mode)
        assert(#batch <= 65536 and not batch:find("[%z']"))
        local shell = "printf '%s' '" .. batch .. "' | TZ=UTC nft " .. mode .. " -f /proc/self/fd/0"
        assert(command(shell, 16, true) == "")
    end
    submit("-c")
    if provider.snapshot(target).revision ~= expected then return "conflict" end
    if not guard() then return "forbidden" end
    submit("")
    local verified = provider.snapshot(target)
    assert(verified.revision ~= expected and equal(verified.value, value))
    return "accepted"
end

return provider
