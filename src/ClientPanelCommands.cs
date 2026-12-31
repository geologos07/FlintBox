// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Text.RegularExpressions;

namespace FlintBox;

internal enum ClientPanelAction { Reset, AutoRemove, Block }

public sealed partial class Router
{
    private const string ClientPanelUnknown =
        "Роутер не подтвердил результат. Действие могло выполниться. Обновите данные перед повтором.";

    internal static string BuildClientPanelScript(ClientPanelAction action, string? mac, bool expected)
    {
        string operation = action switch
        {
            ClientPanelAction.Reset => "reset",
            ClientPanelAction.AutoRemove => "cache",
            ClientPanelAction.Block => "block",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (action == ClientPanelAction.Block)
        {
            if (mac is null || !Regex.IsMatch(mac, @"\A[0-9a-fA-F][02468aAcCeE](?::[0-9a-fA-F]{2}){5}\z") ||
                mac == "00:00:00:00:00:00")
                throw new InvalidDataException("Некорректный MAC-адрес клиента.");
            mac = mac.ToLowerInvariant();
        }
        else
        {
            mac = "";
        }

        return $$$"""
            set -eu
            export LC_ALL=C
            exec 2>/dev/null
            reply() { printf 'FBX_CLIENT_PANEL %s\n' "$1"; }
            [ "$(id -u)" = 0 ] &&
                [ "$(cat /tmp/sysinfo/board_name)" = glinet,gl-mt6000 ] &&
                [ "$(cat /etc/glversion)" = 4.11.5 ] &&
                command -v timeout >/dev/null && command -v lua >/dev/null &&
                command -v flock >/dev/null || { reply UNSUPPORTED; exit 0; }
            exec 9</etc/config
            flock -n 9 && [ ! -e /tmp/flintbox-network/active ] || { reply BUSY; exit 0; }
            result=$(timeout -k 2 16 lua - 9<&- <<'FBX_CLIENT_LUA'
            local action, target, expected = '{{{operation}}}', '{{{mac}}}', {{{(action != ClientPanelAction.Reset && expected ? "true" : "false")}}}
            local started = false

            local function ipv4(s)
              if type(s) ~= 'string' then return false end
              local a,b,c,d = s:match('^(%d+)%.(%d+)%.(%d+)%.(%d+)$')
              if not a then return false end
              for _,part in ipairs({a,b,c,d}) do
                if #part > 3 or tonumber(part) > 255 or tostring(tonumber(part)) ~= part then return false end
              end
              return true
            end

            local function mac(s)
              if type(s) ~= 'string' or not s:match('^%x%x:%x%x:%x%x:%x%x:%x%x:%x%x$') or
                  s == '00:00:00:00:00:00' or tonumber(s:sub(1,2),16) % 2 ~= 0 then return nil end
              return s:lower()
            end

            local function read_command(cmd)
              local p = assert(io.popen(cmd.." && printf '\\nFBX_IP_OK\\n'"))
              local data = p:read(4096)
              local extra = p:read(1)
              p:close()
              return not extra and data and data:match('^(.*)\nFBX_IP_OK\n$')
            end

            local function succeeds(value, status)
              return (status == nil or status == 0) and
                (value == nil or value == 0 or type(value) == 'table' and next(value) == nil)
            end

            local function run()
              local peer,server = (os.getenv('FLINTBOX_SSH_CONNECTION') or ''):match('^([%d%.]+) %d+ ([%d%.]+) %d+$')
              if not ipv4(peer) or not ipv4(server) or peer == server then return 'PROTECTED' end
              local u = assert(require('ubus').connect())
              local function clients()
                local list = u:call('gl-clients','list',{})
                assert(type(list) == 'table' and type(list.clients) == 'table')
                return list
              end

              -- The vendor Wi-Fi clients RPC normally runs inside oui-httpd.
              ngx = {var={remote_addr=peer}}

              if action == 'block' then
                local uci = require('uci')
                local vendor = dofile('/usr/lib/oui-httpd/rpc/black_white_list')
                local function blocked()
                  if uci.cursor():get('gl-black_white_list','global','enable') ~= '1' then return nil end
                  local config = vendor.get_config({})
                  if type(config) ~= 'table' or config.mode ~= 'black' then return nil end
                  if config.black_mac == nil then return false end
                  if type(config.black_mac) ~= 'table' then return nil end
                  local seen, count, last = {}, 0, 0
                  for key,value in pairs(config.black_mac) do
                    local normalized = mac(value)
                    if type(key) ~= 'number' or key < 1 or key % 1 ~= 0 or
                        not normalized or seen[normalized] then return nil end
                    seen[normalized], count, last = true, count + 1, math.max(last,key)
                  end
                  if count ~= last then return nil end
                  return seen[target] == true
                end

                if server ~= uci.cursor():get('network','lan','ipaddr') then return 'PROTECTED' end
                local route = read_command('ip -4 route get '..peer)
                if not route or not route:find(' dev br%-lan%s') or route:find(' via ') then return 'PROTECTED' end
                local own, matches, targets = nil, 0, 0
                for key,client in pairs(clients().clients) do
                  if type(client) ~= 'table' then return 'PROTECTED' end
                  if client.ip == peer then
                    matches = matches + 1
                    local identity = mac(client.mac)
                    if not identity or identity ~= mac(key) or client.online ~= true then return 'PROTECTED' end
                    own = identity
                  end
                  if mac(key) == target or mac(client.mac) == target then
                    if mac(key) ~= target or mac(client.mac) ~= target or (not expected and client.online ~= true) then return 'STALE' end
                    targets = targets + 1
                  end
                end
                local neighbor = read_command('ip -4 neigh show to '..peer..' dev br-lan')
                local neighbor_ip, neighbor_mac, neighbor_state
                if neighbor and neighbor:match('^[^\n]+\n?$') then
                  neighbor_ip, neighbor_mac, neighbor_state = neighbor:match('^(%S+) .*lladdr%s+(%S+).*%s(%u+)%s*$')
                end
                local usable = ({REACHABLE=true, STALE=true, DELAY=true, PROBE=true, PERMANENT=true})[neighbor_state]
                if matches ~= 1 or neighbor_ip ~= peer or own ~= mac(neighbor_mac) or
                    not usable or (not expected and own == target) then return 'PROTECTED' end
                if not expected and targets ~= 1 then return 'STALE' end
                local previous = blocked()
                if previous == nil then return 'MODE' end
                if previous ~= expected then return 'STALE' end
                if type(vendor.set_single_mac) ~= 'function' then return 'UNSUPPORTED' end
                started = true
                local value,status = vendor.set_single_mac({mode='black',operate=expected and 'del' or 'add',mac=target})
                if not succeeds(value,status) or blocked() ~= (not expected) then return 'UNKNOWN' end
                return 'OK'
              end

              require('oui.utils').get_client_data_by_socket = function(cmd)
                assert(cmd == 'list')
                return clients()
              end
              local write_method = ({reset='clean_traffic', cache='modify_cache_offline'})[action]
              local writes = 0
              require('oui.ubus').call = function(object, method, params)
                assert(object == 'gl-clients')
                if method == 'status' then return assert(u:call(object,method,params or {})) end
                assert(started and write_method and method == write_method and writes == 0)
                writes = writes + 1
                local value,status = u:call(object,method,params or {})
                assert(succeeds(value,status))
                return value,status
              end

              local vendor = dofile('/usr/lib/oui-httpd/rpc/clients')
              if action == 'cache' then
                local function auto_remove()
                  local state = u:call('gl-clients','status',{})
                  assert(type(state) == 'table' and type(state.auto_remove_offline) == 'boolean')
                  return state.auto_remove_offline
                end
                if auto_remove() ~= expected then return 'STALE' end
                if type(vendor.set_cache_offline) ~= 'function' then return 'UNSUPPORTED' end
                started = true
                local value,status = vendor.set_cache_offline({auto_remove_offline=not expected})
                if writes ~= 1 or not succeeds(value,status) or auto_remove() ~= (not expected) then return 'UNKNOWN' end
                return 'OK'
              end

              local function total(s)
                if type(s) == 'number' and s >= 0 and s < 9007199254740992 and s % 1 == 0 then
                  s = string.format('%.0f', s)
                end
                assert(type(s) == 'string' and #s <= 20 and s:match('^%d+$'))
                local digits = s:gsub('^0+', '')
                return digits == '' and '0' or digits
              end

              if type(vendor.clean_traffic) ~= 'function' then return 'UNSUPPORTED' end
              local before = clients().clients
              for _,client in pairs(before) do
                total(client.total_rx)
                total(client.total_tx)
              end
              started = true
              local value,status = vendor.clean_traffic({})
              if writes ~= 1 or not succeeds(value,status) then return 'UNKNOWN' end
              local after = clients().clients
              for key,client in pairs(before) do
                local current = after[key]
                if current then
                  for _,field in ipairs({'total_rx','total_tx'}) do
                    local old, new = total(client[field]), total(current[field])
                    -- Existing traffic may resume immediately after reset.
                    if old ~= '0' and (#new > #old or #new == #old and new >= old) then return 'UNKNOWN' end
                  end
                end
              end
              return 'OK'
            end

            local ok, result = pcall(run)
            print(ok and result or (started and 'UNKNOWN' or 'UNAVAILABLE'))
            FBX_CLIENT_LUA
            ) || { reply UNKNOWN; exit 0; }
            case "$result" in
              OK|UNSUPPORTED|PROTECTED|MODE|STALE|UNAVAILABLE|UNKNOWN) reply "$result" ;;
              *) reply UNKNOWN ;;
            esac
            """;
    }

    internal static void ReadClientPanelCommandResult(string response)
    {
        switch (response)
        {
            case "FBX_CLIENT_PANEL OK": return;
            case "FBX_CLIENT_PANEL UNSUPPORTED":
                throw new InvalidDataException("Для действия нужны GL-MT6000, прошивка 4.11.5, права UID 0 и штатные службы.");
            case "FBX_CLIENT_PANEL PROTECTED":
                throw new InvalidDataException("Действие недоступно для управляющего устройства или не удалось однозначно определить текущий SSH-клиент.");
            case "FBX_CLIENT_PANEL MODE":
                throw new InvalidDataException("Изменение доступно только при включённом чёрном списке GL.iNet.");
            case "FBX_CLIENT_PANEL BUSY":
                throw new InvalidDataException("На роутере уже выполняется операция. Обновите список клиентов.");
            case "FBX_CLIENT_PANEL STALE":
                throw new InvalidDataException("Состояние клиентов изменилось. Обновите список и подтвердите действие снова.");
            case "FBX_CLIENT_PANEL UNAVAILABLE":
                throw new InvalidDataException("Не удалось подтвердить состояние штатных служб клиентов.");
            default:
                throw new InvalidDataException(ClientPanelUnknown);
        }
    }

#if !FLINTBOX_TESTS
    internal static async Task ApplyClientPanel(Profile profile, string? password, ClientPanelAction action,
        string? mac, bool expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (LocalObservation.BlockReason() is string block) throw new InvalidDataException(block);
        string script = BuildClientPanelScript(action, mac, expected);
        string response;
        try
        {
            response = await RunNetworkScript(profile, password, script, token, true);
        }
        catch (Exception ex) when (ex is IOException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new IOException($"{ClientPanelUnknown} {ex.Message}", ex);
        }
        ReadClientPanelCommandResult(response);
    }
#endif
}
