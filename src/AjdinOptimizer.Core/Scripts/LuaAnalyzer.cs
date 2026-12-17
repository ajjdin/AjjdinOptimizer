using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AjdinOptimizer.Model;

namespace AjdinOptimizer.Scripts
{
    /// <summary>
    /// Static analysis of FiveM Lua resources for the usual resmon killers.
    /// Report only - scripts are never modified automatically.
    /// </summary>
    public static class LuaAnalyzer
    {
        private static readonly string[] ExpensiveNatives =
        {
            "GetEntityCoords", "GetDistanceBetweenCoords", "DrawMarker", "DrawText3D", "GetClosestVehicle", "GetClosestObjectOfType",
            "GetGamePool", "GetActivePlayers", "GetPlayerPed", "IsEntityOnScreen", "GetVehiclePedIsIn", "World3dToScreen2d",
            "GetClosestPed", "StartShapeTestRay", "StartExpensiveSynchronousShapeTestLosProbe", "GetPedBoneCoords",
            "TriggerServerEvent", "TriggerEvent", "exports"
        };

        private class Token
        {
            public string Text;
            public int Line;
        }

        /// <summary>Removes comments and string contents (keeps line numbers).</summary>
        private static List<Token> Tokenize(string src)
        {
            var tokens = new List<Token>();
            int i = 0, line = 1, n = src.Length;
            var sb = new StringBuilder();
            while (i < n)
            {
                char c = src[i];
                if (c == '\n') { line++; i++; continue; }
                if (char.IsWhiteSpace(c)) { i++; continue; }

                // comments
                if (c == '-' && i + 1 < n && src[i + 1] == '-')
                {
                    if (i + 3 < n && src[i + 2] == '[' && (src[i + 3] == '[' || src[i + 3] == '='))
                    {
                        int eq = 0; int j = i + 3;
                        while (j < n && src[j] == '=') { eq++; j++; }
                        if (j < n && src[j] == '[')
                        {
                            string close = "]" + new string('=', eq) + "]";
                            int end = src.IndexOf(close, j + 1, StringComparison.Ordinal);
                            if (end < 0) end = n;
                            for (int k = i; k < Math.Min(n, end); k++) if (src[k] == '\n') line++;
                            i = Math.Min(n, end + close.Length);
                            continue;
                        }
                    }
                    while (i < n && src[i] != '\n') i++;
                    continue;
                }

                // long strings [[ ]] / [==[ ]==]
                if (c == '[' && i + 1 < n && (src[i + 1] == '[' || src[i + 1] == '='))
                {
                    int eq = 0; int j = i + 1;
                    while (j < n && src[j] == '=') { eq++; j++; }
                    if (j < n && src[j] == '[')
                    {
                        string close = "]" + new string('=', eq) + "]";
                        int end = src.IndexOf(close, j + 1, StringComparison.Ordinal);
                        if (end < 0) end = n;
                        for (int k = i; k < Math.Min(n, end); k++) if (src[k] == '\n') line++;
                        tokens.Add(new Token { Text = "\"\"", Line = line });
                        i = Math.Min(n, end + close.Length);
                        continue;
                    }
                }

                // strings
                if (c == '"' || c == '\'' || c == '`')
                {
                    char q = c; int startLine = line; i++;
                    sb.Clear();
                    while (i < n && src[i] != q)
                    {
                        if (src[i] == '\\' && i + 1 < n) { i += 2; continue; }
                        if (src[i] == '\n') { line++; if (q != '`') break; }
                        sb.Append(src[i]);
                        i++;
                    }
                    i++;
                    tokens.Add(new Token { Text = q == '`' ? "`" + sb + "`" : "\"" + sb + "\"", Line = startLine });
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    int st = i;
                    while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                    tokens.Add(new Token { Text = src.Substring(st, i - st), Line = line });
                    continue;
                }
                if (char.IsDigit(c))
                {
                    int st = i;
                    while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '.' || src[i] == 'x' || src[i] == 'X')) i++;
                    tokens.Add(new Token { Text = src.Substring(st, i - st), Line = line });
                    continue;
                }
                tokens.Add(new Token { Text = c.ToString(), Line = line });
                i++;
            }
            return tokens;
        }

        /// <summary>Finds the token index of the "end" that closes the block opened at <paramref name="openIdx"/>.</summary>
        private static int FindBlockEnd(List<Token> t, int openIdx)
        {
            int depth = 0;
            for (int i = openIdx; i < t.Count; i++)
            {
                string s = t[i].Text;
                if (s == "function" || s == "if" || s == "do") depth++;
                else if (s == "repeat") depth++;
                else if (s == "end" || s == "until") { depth--; if (depth == 0) return i; }
                // "while ... do" and "for ... do": the opener is "do", so skip counting the keyword itself
            }
            return t.Count - 1;
        }

        public static void AnalyzeFile(string path, string relPath, List<Issue> issues)
        {
            string src;
            try { src = File.ReadAllText(path); } catch { return; }
            var t = Tokenize(src);
            bool isClient = relPath.IndexOf("client", StringComparison.OrdinalIgnoreCase) >= 0 || relPath.IndexOf("cl_", StringComparison.OrdinalIgnoreCase) >= 0;

            void Add(IssueSeverity sev, string code, string msg, int line) => issues.Add(new Issue(sev, code, msg, relPath, line));

            for (int i = 0; i < t.Count; i++)
            {
                string s = t[i].Text;

                // while true do ... end
                if (s == "while" && i + 2 < t.Count && t[i + 1].Text == "true" && t[i + 2].Text == "do")
                {
                    int doIdx = i + 2;
                    int endIdx = FindBlockEnd(t, doIdx);
                    var body = t.GetRange(doIdx + 1, Math.Max(0, endIdx - doIdx - 1));
                    var waits = new List<string>();
                    for (int k = 0; k < body.Count; k++)
                    {
                        var bt = body[k].Text;
                        if ((bt == "Wait" || bt == "Citizen") && k + 1 < body.Count)
                        {
                            int a = k + 1;
                            if (bt == "Citizen") { if (a + 1 < body.Count && body[a].Text == "." && body[a + 1].Text == "Wait") a += 2; else continue; }
                            if (a < body.Count && body[a].Text == "(" && a + 1 < body.Count) waits.Add(body[a + 1].Text);
                        }
                        if (bt == "Sleep" || bt == "SetTimeout") waits.Add("?");
                    }
                    int line = t[i].Line;
                    if (waits.Count == 0)
                    {
                        Add(IssueSeverity.Critical, "LUA_LOOP_NO_WAIT", "'while true do' bez Wait() - zamrzava klijent/server (beskonačna petlja).", line);
                    }
                    else if (waits.All(w => w == "0") || waits.All(w => w == ")"))
                    {
                        var natives = body.Select(b => b.Text).Where(x => ExpensiveNatives.Contains(x)).Distinct().ToList();
                        if (natives.Count > 0)
                            Add(IssueSeverity.Warning, "LUA_WAIT0_HEAVY", $"Petlja sa Wait(0) svaki frame zove: {string.Join(", ", natives.Take(6))}. Koristi dinamički sleep (npr. 1000 ms kad je igrač daleko).", line);
                        else
                            Add(IssueSeverity.Info, "LUA_WAIT0", "Petlja sa Wait(0) - opravdano samo za crtanje/kontrole svaki frame.", line);
                    }
                    // table.insert inside loop
                    for (int k = 0; k + 2 < body.Count; k++)
                    {
                        if (body[k].Text == "table" && body[k + 1].Text == "." && body[k + 2].Text == "insert")
                        {
                            Add(IssueSeverity.Info, "LUA_TABLE_INSERT", "table.insert u petlji - brže je t[#t+1] = v.", body[k].Line);
                            break;
                        }
                    }
                    // GetHashKey inside loop
                    for (int k = 0; k < body.Count; k++)
                    {
                        if (body[k].Text == "GetHashKey")
                        {
                            Add(IssueSeverity.Info, "LUA_HASH_IN_LOOP", "GetHashKey u petlji - koristi `ime` (backtick hash se računa jednom) ili keširaj u lokalnu varijablu.", body[k].Line);
                            break;
                        }
                    }
                }

                if (s == "GetDistanceBetweenCoords")
                    Add(IssueSeverity.Info, "LUA_DISTANCE_NATIVE", "GetDistanceBetweenCoords je spor - koristi #(vec1 - vec2).", t[i].Line);

                if (s == "GetPlayerPed" && i + 3 < t.Count && t[i + 1].Text == "(" && t[i + 2].Text == "-" && t[i + 3].Text == "1")
                    Add(IssueSeverity.Info, "LUA_GETPLAYERPED", "GetPlayerPed(-1) -> koristi PlayerPedId() (i keširaj ga).", t[i].Line);

                if (s == "Citizen" && i + 2 < t.Count && t[i + 1].Text == "." && (t[i + 2].Text == "CreateThread" || t[i + 2].Text == "Wait"))
                {
                    // only report once per file
                    if (!issues.Any(x => x.File == relPath && x.Code == "LUA_CITIZEN_PREFIX"))
                        Add(IssueSeverity.Info, "LUA_CITIZEN_PREFIX", "Citizen.CreateThread/Citizen.Wait - kraće i malo brže je CreateThread/Wait.", t[i].Line);
                }

                if (!isClient && s == "MySQL" && i + 2 < t.Count && t[i + 1].Text == "." && t[i + 2].Text == "Sync")
                    Add(IssueSeverity.Warning, "LUA_MYSQL_SYNC", "MySQL.Sync blokira server thread - koristi async/await varijantu.", t[i].Line);
            }
        }

        public static void AnalyzeManifest(string path, string relPath, List<Issue> issues)
        {
            string src;
            try { src = File.ReadAllText(path); } catch { return; }
            if (Path.GetFileName(path).Equals("__resource.lua", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new Issue(IssueSeverity.Warning, "MANIFEST_OLD", "__resource.lua je zastario - pređi na fxmanifest.lua (fx_version 'cerulean').", relPath, 1));
                return;
            }
            if (!Regex.IsMatch(src, @"lua54\s+['""]yes['""]", RegexOptions.IgnoreCase))
                issues.Add(new Issue(IssueSeverity.Info, "MANIFEST_LUA54", "Nema lua54 'yes' - Lua 5.4 je brža i troši manje memorije.", relPath, 1));
            var m = Regex.Match(src, @"fx_version\s+['""](\w+)['""]");
            if (m.Success && (m.Groups[1].Value == "adamant" || m.Groups[1].Value == "bodacious"))
                issues.Add(new Issue(IssueSeverity.Info, "MANIFEST_FXVERSION", $"fx_version '{m.Groups[1].Value}' je star - koristi 'cerulean'.", relPath, 1));
        }
    }
}
