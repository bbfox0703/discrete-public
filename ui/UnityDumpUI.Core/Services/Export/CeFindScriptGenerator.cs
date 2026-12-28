// CeFindScriptGenerator.cs — the "Find" entry a CE XML export puts in each array, List and
// dictionary: tick it, type part of a value, and CE selects the first record below it that
// holds that text.
//
// The script finds what to search from where it sits (memrec.Parent, and the records after
// it there), never from a description or an ID: descriptions repeat across a table and CE
// renumbers IDs when records are pasted, while the entry moves with its collection.
//
// The hit is selected from a timer: CE runs the script inside the checkbox's mouse-down, and
// the tree view selects the clicked row once that returns.
//
// A record at +X is read through its parent's address as CE last computed it, which it does
// when it draws the row. A closed group of a list the game has reallocated would be read at
// the old buffer, so CurrentAddress, which recomputes it, is read on every group on the way.

using System.Text;

namespace UnityDumpUI.Core.Services.Export;

public static class CeFindScriptGenerator
{
    /// <summary>The entry's description in CE's address list.</summary>
    public const string Description = "Find (tick, then type part of a value)";

    /// <summary>Bump when the shared functions change, so a table holding both an older and a
    /// newer entry runs the newer ones.</summary>
    public const int SharedVersion = 2;

    /// <summary>The Auto Assembler script; the same text for every collection.</summary>
    public static string Build()
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("[ENABLE]");
        sb.AppendLine("{$lua}");
        sb.AppendLine("if syntaxcheck then return end");
        AaLuaLoader.AppendHadErrorReset(sb);
        sb.AppendLine("-- Shared by every Find entry: defined once per CE session, or again by a newer entry.");
        sb.Append("if (_G.DISCRETE_FIND_V or 0) < ").Append(SharedVersion).AppendLine(" then");
        sb.Append("  _G.DISCRETE_FIND_V = ").Append(SharedVersion).AppendLine();
        sb.AppendLine("""
                        local function same(a, b) return userDataToInteger(a) == userDataToInteger(b) end
                        local function refresh(r) pcall(function() return r.CurrentAddress end) end
                        -- The text CE shows for a record: its value, and a drop-down item's name beside it.
                        -- Bytes, not characters: lower() leaves UTF-8 alone, so Japanese and Chinese match as typed.
                        local function shown(r)
                          local ok, v = pcall(function() return r.Value end)
                          if not ok or v == nil or v == '' or v == '??' then return nil end
                          local n = 0
                          pcall(function() n = r.DropDownCount or 0 end)
                          for i = 0, n - 1 do
                            local name = nil
                            pcall(function() if r.DropDownValue[i] == v then name = r.DropDownDescription[i] end end)
                            if name ~= nil then return v .. ' ' .. name end
                          end
                          return v
                        end
                        local function first(rec, from, needle)
                          for i = from, rec.Count - 1 do
                            local c = rec.Child[i]
                            if c.Type ~= vtAutoAssembler then
                              if c.Count > 0 then
                                refresh(c)
                                local hit = first(c, 0, needle)
                                if hit ~= nil then return hit end
                              elseif not c.IsGroupHeader then
                                local v = shown(c)
                                if v ~= nil and string.find(string.lower(v), needle, 1, true) then return c end
                              end
                            end
                          end
                          return nil
                        end
                        -- The first record after `after` under `root`, in the order CE lists them, whose
                        -- value holds `text` (any case).
                        _G.DiscreteFindAfter = function(root, after, text)
                          local chain, p = {}, root
                          while p ~= nil do table.insert(chain, 1, p); p = p.Parent end
                          for _, g in ipairs(chain) do refresh(g) end
                          local from = 0
                          for i = 0, root.Count - 1 do
                            if same(root.Child[i], after) then from = i + 1; break end
                          end
                          return first(root, from, string.lower(text))
                        end
                        -- Show `rec`: tick every group from `root` down to it (a group hides its children
                        -- until it is ticked), select it, and scroll the list to it.
                        _G.DiscreteReveal = function(root, rec)
                          local chain, p = {}, rec.Parent
                          while p ~= nil and not same(p, root) do table.insert(chain, 1, p); p = p.Parent end
                          table.insert(chain, 1, root)
                          for _, g in ipairs(chain) do g.Active = true; g.Collapsed = false end
                          local timer = createTimer(nil, false)
                          timer.Interval = 50
                          timer.OnTimer = function(t)
                            t.destroy()
                            pcall(function()   -- the record may be deleted by now
                              local list = getAddressList()
                              list.setSelectedRecord(rec)
                              local node = list.List.Selected
                              if node ~= nil then node.makeVisible() end
                            end)
                          end
                          timer.Enabled = true
                        end
                      end
                      local root = memrec and memrec.Parent
                      if root == nil then
                        _G.DISCRETE_HAD_ERROR = true
                        print('[Discrete] Find: this entry searches the array or dictionary it sits in; move it back into one')
                      else
                        local text = inputQuery('Find in ' .. root.Description, 'Part of a value (any type, any case):',
                                                _G.DISCRETE_FIND_LAST or '')
                        if text ~= nil and text ~= '' then
                          _G.DISCRETE_FIND_LAST = text
                          local hit = DiscreteFindAfter(root, memrec, text)
                          if hit ~= nil then
                            DiscreteReveal(root, hit)
                          else
                            showMessage('No value under ' .. root.Description .. ' contains "' .. text .. '"')
                          end
                        end
                      end
                      """);
        AaLuaLoader.AppendDeferredUntick(sb);
        AaLuaLoader.AppendCloseLuaEngineTail(sb);
        sb.AppendLine();
        // Nothing to undo, and nothing that would close the Lua Engine over an error [ENABLE] printed.
        sb.AppendLine("[DISABLE]");
        sb.AppendLine("{$lua}");
        sb.AppendLine("-- Find has no teardown: tick the entry again to search again");
        return sb.ToString();
    }
}
