using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 毫秒级离线 SCL / DB / UDT / OB 静态预检引擎（lint_scl_v16）：
    /// 在导入 TIA Portal V16 编译前拦截注释/字符串未闭合、块/声明段/控制流配对缺失、
    /// C/Python 风格误写运算符（== / != / && / ||）、常见漏分号以及多文件依赖环，并输出拓扑导入顺序。
    /// </summary>
    internal static class LadV16SclLinter
    {
        private const int MaxTotalChars = 4 * 1024 * 1024;

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class FileEntry
        {
            public string Name { get; set; } = "";
            public string Language { get; set; } = "SCL";
            [JsonRequired] public string Code { get; set; } = "";
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            public string Name { get; set; } = "";
            public string Language { get; set; } = "SCL";
            public string Code { get; set; } = "";
            public FileEntry[] Files { get; set; } = Array.Empty<FileEntry>();
            public bool CheckDependencyOrder { get; set; } = true;
        }

        internal sealed class Diagnostic
        {
            public string Severity { get; set; } = "error";
            public string Rule { get; set; } = "";
            public int Line { get; set; }
            public string Message { get; set; } = "";
            public string Snippet { get; set; } = "";
        }

        private sealed class Token
        {
            public string Kind { get; set; } = ""; // word, quoted, sym, newline
            public string Value { get; set; } = "";
            public int Line { get; set; }
        }

        private sealed class Frame
        {
            public string Opener { get; set; } = "";
            public string ExpectedCloser { get; set; } = "";
            public string Category { get; set; } = ""; // block, var, struct, region, control
            public int Line { get; set; }
            public bool SawAux { get; set; } // THEN / OF / DO / UNTIL
        }

        private static readonly Dictionary<string, (string Closer, string Category)> Openers =
            new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["FUNCTION"] = ("END_FUNCTION", "block"),
                ["FUNCTION_BLOCK"] = ("END_FUNCTION_BLOCK", "block"),
                ["DATA_BLOCK"] = ("END_DATA_BLOCK", "block"),
                ["TYPE"] = ("END_TYPE", "block"),
                ["ORGANIZATION_BLOCK"] = ("END_ORGANIZATION_BLOCK", "block"),
                ["VAR"] = ("END_VAR", "var"),
                ["VAR_INPUT"] = ("END_VAR", "var"),
                ["VAR_OUTPUT"] = ("END_VAR", "var"),
                ["VAR_IN_OUT"] = ("END_VAR", "var"),
                ["VAR_TEMP"] = ("END_VAR", "var"),
                ["VAR_CONSTANT"] = ("END_VAR", "var"),
                ["STRUCT"] = ("END_STRUCT", "struct"),
                ["REGION"] = ("END_REGION", "region"),
                ["IF"] = ("END_IF", "control"),
                ["CASE"] = ("END_CASE", "control"),
                ["FOR"] = ("END_FOR", "control"),
                ["WHILE"] = ("END_WHILE", "control"),
                ["REPEAT"] = ("END_REPEAT", "control")
            };

        private static readonly HashSet<string> Closers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "END_FUNCTION", "END_FUNCTION_BLOCK", "END_DATA_BLOCK", "END_TYPE", "END_ORGANIZATION_BLOCK",
            "END_VAR", "END_STRUCT", "END_REGION",
            "END_IF", "END_CASE", "END_FOR", "END_WHILE", "END_REPEAT"
        };

        private static readonly HashSet<string> EndNeedsSemicolon = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "END_IF", "END_CASE", "END_FOR", "END_WHILE", "END_REPEAT", "END_STRUCT"
        };

        private static readonly HashSet<string> BlockOpeners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FUNCTION", "FUNCTION_BLOCK", "DATA_BLOCK", "TYPE", "ORGANIZATION_BLOCK"
        };

        public static object Schema()
        {
            return new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    name = new { type = "string", maxLength = 256, description = "单文件预检时的源码名称（如 FB_Motor.scl）。" },
                    language = new { type = "string", maxLength = 16, @default = "SCL", description = "源码语言（SCL/DB/UDT/OB）。" },
                    code = new { type = "string", maxLength = MaxTotalChars, description = "单文件预检时的完整源码文本（与 files 二选一）。" },
                    files = new
                    {
                        type = "array",
                        maxItems = 128,
                        description = "多文件批量预检列表（与 code 二选一），支持自动拓扑依赖排序与环检出。",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "code" },
                            properties = new
                            {
                                name = new { type = "string", maxLength = 256 },
                                language = new { type = "string", maxLength = 16, @default = "SCL" },
                                code = new { type = "string", maxLength = MaxTotalChars }
                            }
                        }
                    },
                    checkDependencyOrder = new { type = "boolean", @default = true, description = "是否在结果中输出 UDT→FC→FB→DB→OB 依赖拓扑排序及循环依赖告警。" }
                }
            };
        }

        /// <summary>
        /// 供原生写路径（plc_batch_generate_sources / plc_patch_and_batch_tags）在进入 TIA 事务前做离线预检。
        /// </summary>
        internal static List<Diagnostic> LintCode(string code)
        {
            var diags = new List<Diagnostic>();
            LintSingle(code ?? "", diags);
            return diags;
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            var entries = new List<FileEntry>();
            if (input.Files != null && input.Files.Length > 0)
            {
                if (!string.IsNullOrEmpty(input.Code))
                    throw new ArgumentException("请仅提供 code（单文件）或 files（多文件数组）之一，不要同时提供。");
                if (input.Files.Length > 128)
                    throw new ArgumentException("单次 SCL 预检最多支持 128 份源码。");
                for (int i = 0; i < input.Files.Length; i++)
                {
                    var f = input.Files[i] ?? throw new ArgumentException("files 条目不能为 null。");
                    entries.Add(new FileEntry
                    {
                        Name = string.IsNullOrWhiteSpace(f.Name) ? ("source_" + (i + 1) + ".scl") : f.Name.Trim(),
                        Language = string.IsNullOrWhiteSpace(f.Language) ? "SCL" : f.Language.Trim().ToUpperInvariant(),
                        Code = f.Code ?? ""
                    });
                }
            }
            else if (!string.IsNullOrEmpty(input.Code))
            {
                entries.Add(new FileEntry
                {
                    Name = string.IsNullOrWhiteSpace(input.Name) ? "source.scl" : input.Name.Trim(),
                    Language = string.IsNullOrWhiteSpace(input.Language) ? "SCL" : input.Language.Trim().ToUpperInvariant(),
                    Code = input.Code
                });
            }
            else
            {
                throw new ArgumentException("必须提供 code 或非空 files 数组进行 SCL/DB/UDT 预检。");
            }

            long totalChars = 0;
            foreach (var e in entries)
            {
                totalChars += e.Code.Length;
                if (totalChars > MaxTotalChars)
                    throw new ArgumentException("SCL 预检总源码字符数超过 4 MiB 上限。");
            }

            var fileReports = new List<object>(entries.Count);
            int totalErrors = 0;
            int totalWarnings = 0;

            foreach (var entry in entries)
            {
                var diags = new List<Diagnostic>();
                var blocks = LintSingle(entry.Code, diags);
                int errs = diags.Count(d => d.Severity == "error");
                int warns = diags.Count(d => d.Severity == "warning");
                totalErrors += errs;
                totalWarnings += warns;
                fileReports.Add(new
                {
                    name = entry.Name,
                    language = entry.Language,
                    ok = errs == 0,
                    errorCount = errs,
                    warningCount = warns,
                    declaredBlocks = blocks,
                    diagnostics = diags.Select(d => new
                    {
                        severity = d.Severity,
                        rule = d.Rule,
                        line = d.Line,
                        message = d.Message,
                        snippet = d.Snippet
                    }).ToArray()
                });
            }

            object[] recommendedOrder = Array.Empty<object>();
            string[][] dependencyCycles = Array.Empty<string[]>();
            string[] dependencyErrors = Array.Empty<string>();
            if (input.CheckDependencyOrder && entries.Count > 0)
            {
                var batch = entries.Select((e, idx) => new PlcSourceVelocity.SourceBatchEntry
                {
                    OriginalIndex = idx,
                    Name = e.Name,
                    Language = e.Language,
                    Code = e.Code
                }).ToList();
                List<PlcSourceVelocity.OrderedBatchItem> ordered;
                var cycles = new List<string[]>();
                try { ordered = PlcSourceVelocity.OrderSourcesByDependency(batch, out cycles); }
                catch (PlcSourceVelocity.DuplicateDeclaration error)
                {
                    totalErrors++;
                    dependencyErrors = new[] { error.Message };
                    ordered = new List<PlcSourceVelocity.OrderedBatchItem>();
                }
                recommendedOrder = ordered.Select((o, pos) => (object)new
                {
                    order = pos + 1,
                    name = o.Entry.Name,
                    primaryKind = o.PrimaryKind,
                    declaredNames = o.DeclaredNames,
                    dependsOn = o.DependsOnEntries
                }).ToArray();
                dependencyCycles = cycles.ToArray();
                if (dependencyCycles.Length > 0) totalWarnings += dependencyCycles.Length;
            }

            return ExtensionWire.Json(new
            {
                format = "tia-scl-lint-v16-v1",
                ok = totalErrors == 0 && dependencyCycles.Length == 0,
                fileCount = entries.Count,
                errorCount = totalErrors,
                warningCount = totalWarnings,
                files = fileReports.ToArray(),
                recommendedImportOrder = recommendedOrder,
                dependencyCycles,
                dependencyErrors,
                nativeCompileVerified = false,
                validationScope = "纯内存离线词法与块/控制流结构预检（毫秒级拦截高频笔误）；最终类型与指令校验仍以博途 V16 原生编译为准。"
            });
        }

        private static void AddDiag(List<Diagnostic> list, string source, string severity, string rule, int line, string message)
        {
            if (list.Count >= 200) return;
            list.Add(new Diagnostic
            {
                Severity = severity,
                Rule = rule,
                Line = line,
                Message = message,
                Snippet = PlcSourceVelocity.ExtractSnippetAroundLine(source, line, 1)
            });
        }

        private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';
        private static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c == '_';

        // Reuse the SCL lexer so comments, strings and quoted symbol names cannot become CPU diagnostics.
        internal static IEnumerable<string> CpuTokens(string code)
        {
            var tokens = Tokenize(code, new List<Diagnostic>());
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Kind != "word") continue;
                var prefix = i > 0 && tokens[i - 1].Kind == "sym" ? tokens[i - 1].Value : "";
                if (prefix == "#" || prefix == ".") continue;
                if (prefix != "%") { yield return tokens[i].Value; continue; }
                var suffix = i + 2 < tokens.Count && tokens[i + 1].Value == "." && tokens[i + 2].Kind == "num"
                    ? "." + tokens[i + 2].Value : "";
                yield return "%" + tokens[i].Value + suffix;
            }
        }

        private static List<Token> Tokenize(string code, List<Diagnostic> diags)
        {
            var tokens = new List<Token>();
            int n = code.Length;
            int i = 0;
            int line = 1;

            while (i < n)
            {
                char c = code[i];

                // 换行
                if (c == '\r')
                {
                    if (i + 1 < n && code[i + 1] == '\n') i++;
                    tokens.Add(new Token { Kind = "newline", Value = "\n", Line = line });
                    line++;
                    i++;
                    continue;
                }
                if (c == '\n')
                {
                    tokens.Add(new Token { Kind = "newline", Value = "\n", Line = line });
                    line++;
                    i++;
                    continue;
                }

                // 空白
                if (char.IsWhiteSpace(c)) { i++; continue; }

                // 单行注释 //
                if (c == '/' && i + 1 < n && code[i + 1] == '/')
                {
                    i += 2;
                    while (i < n && code[i] != '\n' && code[i] != '\r') i++;
                    continue;
                }

                // 块注释 (* ... *)
                if (c == '(' && i + 1 < n && code[i + 1] == '*')
                {
                    int startLine = line;
                    i += 2;
                    bool closed = false;
                    while (i + 1 < n)
                    {
                        if (code[i] == '*' && code[i + 1] == ')') { i += 2; closed = true; break; }
                        if (code[i] == '\n') line++;
                        i++;
                    }
                    if (!closed)
                    {
                        AddDiag(diags, code, "error", "unclosed_block_comment", startLine, "块注释 (* ... *) 未闭合。");
                        break;
                    }
                    continue;
                }

                // 块注释 /* ... */
                if (c == '/' && i + 1 < n && code[i + 1] == '*')
                {
                    int startLine = line;
                    i += 2;
                    bool closed = false;
                    while (i + 1 < n)
                    {
                        if (code[i] == '*' && code[i + 1] == '/') { i += 2; closed = true; break; }
                        if (code[i] == '\n') line++;
                        i++;
                    }
                    if (!closed)
                    {
                        AddDiag(diags, code, "error", "unclosed_block_comment", startLine, "块注释 /* ... */ 未闭合。");
                        break;
                    }
                    continue;
                }

                // 单引号字符串 '...'（支持 $' 转义，不允许跨行）
                if (c == '\'')
                {
                    int startLine = line;
                    i++;
                    bool closed = false;
                    while (i < n && code[i] != '\n' && code[i] != '\r')
                    {
                        if (code[i] == '$' && i + 1 < n) { i += 2; continue; }
                        if (code[i] == '\'') { i++; closed = true; break; }
                        i++;
                    }
                    if (!closed)
                        AddDiag(diags, code, "error", "unclosed_string", startLine, "单引号字符串字面量在行尾未闭合。");
                    tokens.Add(new Token { Kind = "str", Value = "'...'", Line = startLine });
                    continue;
                }

                // 双引号标识符 "..."（不允许跨行）
                if (c == '"')
                {
                    int startLine = line;
                    int start = i + 1;
                    i++;
                    bool closed = false;
                    while (i < n && code[i] != '\n' && code[i] != '\r')
                    {
                        if (code[i] == '"') { closed = true; i++; break; }
                        i++;
                    }
                    if (!closed)
                        AddDiag(diags, code, "error", "unclosed_quoted_identifier", startLine, "双引号符号标识符在行尾未闭合。");
                    string inner = closed ? code.Substring(start, i - start - 1) : code.Substring(start, i - start);
                    tokens.Add(new Token { Kind = "quoted", Value = inner, Line = startLine });
                    continue;
                }

                // 跳过属性花括号 { ... }（如 { S7_Optimized_Access := 'TRUE' }），但检查是否闭合
                if (c == '{')
                {
                    int startLine = line;
                    int depth = 1;
                    i++;
                    while (i < n && depth > 0)
                    {
                        if (code[i] == '{') depth++;
                        else if (code[i] == '}') depth--;
                        else if (code[i] == '\n') line++;
                        i++;
                    }
                    if (depth > 0)
                        AddDiag(diags, code, "error", "unclosed_attribute_brace", startLine, "属性块 { ... } 未闭合。");
                    continue;
                }

                // 关键字/标识符
                if (IsIdentStart(c))
                {
                    int start = i;
                    i++;
                    while (i < n && IsIdentPart(code[i])) i++;
                    tokens.Add(new Token { Kind = "word", Value = code.Substring(start, i - start), Line = line });
                    continue;
                }

                // 数字字面量
                if (char.IsDigit(c))
                {
                    int start = i;
                    i++;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '_' || code[i] == '#' || (code[i] == '.' && i + 1 < n && code[i + 1] != '.'))) i++;
                    tokens.Add(new Token { Kind = "num", Value = code.Substring(start, i - start), Line = line });
                    continue;
                }

                // 多字符符号
                if (i + 1 < n)
                {
                    string two = code.Substring(i, 2);
                    if (two == ":=" || two == "=>" || two == "<>" || two == "<=" || two == ">=" || two == ".." || two == "**"
                        || two == "==" || two == "!=" || two == "&&" || two == "||")
                    {
                        if (two == "==")
                            AddDiag(diags, code, "error", "invalid_scl_operator", line, "检测到非法的 C 风格比较运算符 '=='，SCL 中相等比较应使用单等号 '='。");
                        else if (two == "!=")
                            AddDiag(diags, code, "error", "invalid_scl_operator", line, "检测到非法的 C 风格不等运算符 '!='，SCL 中不等比较应使用 '<>'。");
                        else if (two == "&&")
                            AddDiag(diags, code, "error", "invalid_scl_operator", line, "检测到非法的 C 风格逻辑与 '&&'，SCL 中应使用关键字 'AND'。");
                        else if (two == "||")
                            AddDiag(diags, code, "error", "invalid_scl_operator", line, "检测到非法的 C 风格逻辑或 '||'，SCL 中应使用关键字 'OR'。");
                        tokens.Add(new Token { Kind = "sym", Value = two, Line = line });
                        i += 2;
                        continue;
                    }
                }

                tokens.Add(new Token { Kind = "sym", Value = c.ToString(), Line = line });
                i++;
            }

            return tokens;
        }

        private static string[] LintSingle(string code, List<Diagnostic> diags)
        {
            var tokens = Tokenize(code, diags);
            var nonNl = tokens.Where(t => t.Kind != "newline").ToList();
            var blocks = new List<string>();
            var stack = new Stack<Frame>();

            if (nonNl.Count == 0)
            {
                AddDiag(diags, code, "warning", "empty_source", 1, "源码为空或仅包含注释。");
                return Array.Empty<string>();
            }

            // 1. 括号 () [] 配对校验与块/段/控制流栈校验
            var parenStack = new Stack<(char Ch, int Line)>();
            int inVarDepth = 0;
            int inBlockDepth = 0;
            int pendingAssignment = 0;
            bool forHeader = false;

            for (int i = 0; i < nonNl.Count; i++)
            {
                var tok = nonNl[i];

                if (tok.Kind == "sym")
                {
                    if (parenStack.Count == 0 && tok.Value == ";") pendingAssignment = 0;
                    if (parenStack.Count == 0 && tok.Value == ":=" && !forHeader)
                    {
                        if (pendingAssignment != 0)
                            AddDiag(diags, code, "error", "missing_assignment_semicolon", pendingAssignment, "赋值语句之间缺少分号。");
                        pendingAssignment = tok.Line;
                    }
                    if (tok.Value == "(" || tok.Value == "[")
                    {
                        parenStack.Push((tok.Value[0], tok.Line));
                    }
                    else if (tok.Value == ")" || tok.Value == "]")
                    {
                        char expected = tok.Value == ")" ? '(' : '[';
                        if (parenStack.Count == 0 || parenStack.Peek().Ch != expected)
                            AddDiag(diags, code, "error", "unmatched_bracket", tok.Line, "出现多余或不匹配的闭合括号 '" + tok.Value + "'。");
                        else
                            parenStack.Pop();
                    }
                    continue;
                }

                if (tok.Kind != "word") continue;
                string upper = tok.Value.ToUpperInvariant();

                // 忽略在点号或 # 号之后的字段名（例如 DB1.IF 或 #END_IF 字段名不作为关键字）
                if (i > 0 && nonNl[i - 1].Kind == "sym" && (nonNl[i - 1].Value == "." || nonNl[i - 1].Value == "#"))
                    continue;

                // 忽略变量声明段里作为变量名出现的标识符（例如 "TYPE : Int;" 或 "STRUCT" 之前是变量名）
                if (inVarDepth > 0 && i + 1 < nonNl.Count && nonNl[i + 1].Kind == "sym" && nonNl[i + 1].Value == ":" && upper != "END_VAR")
                    continue;

                if (parenStack.Count == 0)
                {
                    if (upper == "FOR") forHeader = true;
                    if (upper == "DO") forHeader = false;
                    if (pendingAssignment != 0 && (Closers.Contains(upper) || upper == "ELSE" || upper == "ELSIF" ||
                        upper == "UNTIL" || upper == "IF" || upper == "CASE" || upper == "FOR" || upper == "WHILE" ||
                        upper == "RETURN" || upper == "EXIT" || upper == "CONTINUE"))
                    {
                        AddDiag(diags, code, "error", "missing_assignment_semicolon", pendingAssignment, "赋值语句后缺少分号。");
                        pendingAssignment = 0;
                    }
                }

                // 辅助关键字校验
                if (upper == "THEN" && stack.Count > 0 && stack.Peek().Opener == "IF") { stack.Peek().SawAux = true; continue; }
                if (upper == "OF" && stack.Count > 0 && stack.Peek().Opener == "CASE") { stack.Peek().SawAux = true; continue; }
                if (upper == "DO" && stack.Count > 0 && (stack.Peek().Opener == "FOR" || stack.Peek().Opener == "WHILE")) { stack.Peek().SawAux = true; continue; }
                if (upper == "UNTIL" && stack.Count > 0 && stack.Peek().Opener == "REPEAT") { stack.Peek().SawAux = true; continue; }
                if (upper == "ELSIF" && (stack.Count == 0 || stack.Peek().Opener != "IF"))
                {
                    AddDiag(diags, code, "error", "misplaced_elsif", tok.Line, "ELSIF 出现在 IF 语句块之外。");
                    continue;
                }
                if (upper == "ELSE" && (stack.Count == 0 || (stack.Peek().Opener != "IF" && stack.Peek().Opener != "CASE")))
                {
                    AddDiag(diags, code, "error", "misplaced_else", tok.Line, "ELSE 出现在 IF/CASE 语句块之外。");
                    continue;
                }

                // 块/段/控制流开启
                if (Openers.TryGetValue(upper, out var openDef))
                {
                    // 在 VAR 段内：忽略非 VAR/STRUCT 的标识符被当成控制流（仅允许 STRUCT 嵌套）
                    if (inVarDepth > 0 && openDef.Category == "control") continue;
                    // 在数据块/类型内部，TYPE 仅在顶层作为块头
                    if (BlockOpeners.Contains(upper) && inBlockDepth > 0) continue;

                    if (BlockOpeners.Contains(upper))
                    {
                        string bName = (i + 1 < nonNl.Count && (nonNl[i + 1].Kind == "word" || nonNl[i + 1].Kind == "quoted"))
                            ? nonNl[i + 1].Value : "";
                        if (bName.Length > 0) blocks.Add(upper + " " + bName);
                        inBlockDepth++;
                    }
                    else if (openDef.Category == "var")
                    {
                        inVarDepth++;
                    }

                    stack.Push(new Frame
                    {
                        Opener = upper,
                        ExpectedCloser = openDef.Closer,
                        Category = openDef.Category,
                        Line = tok.Line
                    });
                    continue;
                }

                // 块/段/控制流关闭
                if (Closers.Contains(upper))
                {
                    // 检查 TIA Portal V16 必需的分号（END_IF; END_CASE; END_FOR; END_WHILE; END_REPEAT; END_STRUCT;）
                    if (EndNeedsSemicolon.Contains(upper))
                    {
                        bool hasSemi = i + 1 < nonNl.Count && nonNl[i + 1].Kind == "sym" && nonNl[i + 1].Value == ";";
                        if (!hasSemi)
                            AddDiag(diags, code, "error", "missing_semicolon_after_end", tok.Line,
                                "TIA Portal V16 SCL 要求 " + upper + " 后必须跟分号 ';'。");
                    }

                    if (stack.Count == 0)
                    {
                        AddDiag(diags, code, "error", "unexpected_closer", tok.Line, "出现多余的结束关键字 " + upper + "，没有匹配的起始块。");
                        continue;
                    }

                    var top = stack.Peek();
                    if (string.Equals(top.ExpectedCloser, upper, StringComparison.OrdinalIgnoreCase))
                    {
                        stack.Pop();
                        if (top.Category == "block" && inBlockDepth > 0) inBlockDepth--;
                        if (top.Category == "var" && inVarDepth > 0) inVarDepth--;

                        if (top.Category == "control" && !top.SawAux)
                        {
                            string missing = top.Opener == "IF" ? "THEN"
                                : top.Opener == "CASE" ? "OF"
                                : top.Opener == "REPEAT" ? "UNTIL" : "DO";
                            AddDiag(diags, code, "error", "missing_control_keyword", top.Line,
                                top.Opener + " 语句（第 " + top.Line + " 行）缺少必需的关键字 " + missing + "。");
                        }
                    }
                    else
                    {
                        // 尝试向上恢复匹配，精准报出未闭合的内层块
                        var popped = new List<Frame>();
                        bool recovered = false;
                        while (stack.Count > 0)
                        {
                            var f = stack.Pop();
                            if (f.Category == "block" && inBlockDepth > 0) inBlockDepth--;
                            if (f.Category == "var" && inVarDepth > 0) inVarDepth--;
                            if (string.Equals(f.ExpectedCloser, upper, StringComparison.OrdinalIgnoreCase))
                            {
                                recovered = true;
                                break;
                            }
                            popped.Add(f);
                        }
                        if (recovered)
                        {
                            foreach (var unclosed in popped)
                                AddDiag(diags, code, "error", "unclosed_construct", unclosed.Line,
                                    unclosed.Opener + "（第 " + unclosed.Line + " 行）在遇到 " + upper + "（第 " + tok.Line + " 行）前未用 " + unclosed.ExpectedCloser + " 闭合。");
                        }
                        else
                        {
                            // 未找到匹配，压回原栈并报多余关闭
                            for (int p = popped.Count - 1; p >= 0; p--)
                            {
                                stack.Push(popped[p]);
                                if (popped[p].Category == "block") inBlockDepth++;
                                if (popped[p].Category == "var") inVarDepth++;
                            }
                            AddDiag(diags, code, "error", "mismatched_closer", tok.Line,
                                "结束关键字 " + upper + " 与当前未闭合的 " + top.Opener + "（期望 " + top.ExpectedCloser + "，第 " + top.Line + " 行）不匹配。");
                        }
                    }
                }
            }

            while (parenStack.Count > 0)
            {
                var p = parenStack.Pop();
                AddDiag(diags, code, "error", "unclosed_bracket", p.Line, "括号 '" + p.Ch + "' 未闭合。");
            }

            while (stack.Count > 0)
            {
                var unclosed = stack.Pop();
                AddDiag(diags, code, "error", "unclosed_construct", unclosed.Line,
                    unclosed.Opener + "（第 " + unclosed.Line + " 行）缺少对应的结束关键字 " + unclosed.ExpectedCloser + "。");
            }

            if (pendingAssignment != 0)
                AddDiag(diags, code, "error", "missing_assignment_semicolon", pendingAssignment, "赋值语句后缺少分号。");

            // 2. 按行检查：RETURN/EXIT/CONTINUE 缺分号、独立赋值行误用 '=' 替代 ':='
            var lineTokens = new Dictionary<int, List<Token>>();
            foreach (var tok in nonNl)
            {
                if (!lineTokens.TryGetValue(tok.Line, out var list))
                {
                    list = new List<Token>();
                    lineTokens[tok.Line] = list;
                }
                list.Add(tok);
            }

            foreach (var kv in lineTokens.OrderBy(k => k.Key))
            {
                int ln = kv.Key;
                var lt = kv.Value;
                if (lt.Count == 0) continue;

                // 单独一行 RETURN / EXIT / CONTINUE 缺少分号
                if (lt.Count == 1 && lt[0].Kind == "word")
                {
                    string w = lt[0].Value.ToUpperInvariant();
                    if (w == "RETURN" || w == "EXIT" || w == "CONTINUE")
                        AddDiag(diags, code, "warning", "missing_semicolon", ln, "控制语句 " + w + " 末尾可能缺少分号 ';'。");
                }

                // 检测 "x = y;" 形态（既不在 IF/ELSIF/WHILE/UNTIL/FOR/VERSION/CONST 条件中，又在语句顶层用单等号赋值）
                if (lt.Count >= 4 && lt[lt.Count - 1].Kind == "sym" && lt[lt.Count - 1].Value == ";")
                {
                    string firstUpper = lt[0].Kind == "word" ? lt[0].Value.ToUpperInvariant() : "";
                    bool isCondHeader = firstUpper == "IF" || firstUpper == "ELSIF" || firstUpper == "WHILE"
                        || firstUpper == "UNTIL" || firstUpper == "FOR" || firstUpper == "CASE"
                        || firstUpper == "VERSION" || firstUpper == "TITLE" || firstUpper == "CONST";
                    if (!isCondHeader && !lt.Any(t => t.Kind == "sym" && (t.Value == ":=" || t.Value == "=>" || t.Value == ":")))
                    {
                        // 查找顶层（括号深度 0）的 '='
                        int pd = 0;
                        int eqIdx = -1;
                        for (int k = 0; k < lt.Count; k++)
                        {
                            if (lt[k].Kind == "sym" && (lt[k].Value == "(" || lt[k].Value == "[")) pd++;
                            else if (lt[k].Kind == "sym" && (lt[k].Value == ")" || lt[k].Value == "]")) pd--;
                            else if (pd == 0 && lt[k].Kind == "sym" && lt[k].Value == "=") { eqIdx = k; break; }
                        }
                        if (eqIdx > 0 && eqIdx < lt.Count - 2)
                        {
                            AddDiag(diags, code, "warning", "possible_assignment_uses_equals", ln,
                                "检测到独立语句使用单等号 '=' 且无 ':='，在 SCL 中赋值应使用 ':='。");
                        }
                    }
                }
            }

            return blocks.ToArray();
        }
    }
}
