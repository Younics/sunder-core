using System.Text;
using static Sunder.Native.Package.WorkerBindings;

namespace Sunder.Native.Package;

internal static class ViewBindings
{
    internal static void Add(NativeProject project, Dictionary<string, byte[]> files)
    {
        files.Add("bindings.json", project.ViewMetadata());
        var client = new StringBuilder();
        var completions = new StringBuilder();
        var language = project.Package.Ui!.Language;
        if (language == "rust")
        {
            client.AppendLine("use sunder::ui::{Client, Value};");
            foreach (var binding in project.Bindings) Rust(client, completions, binding);
            files.Add("bindings.rs", Source(client.ToString()));
            files.Add(project.ViewEntry, Source(Tool.Template("adapter.rs.in").Replace("@complete@", completions.ToString())));
        }
        else
        {
            var cpp = language == "cpp";
            // These freestanding headers are platform independent. A Rust
            // Worker with a C/C++ panel only needs Clang to compile the view.
            files.Add("sunder_ui.h", Tool.Resource("include/sunder_ui.h"));
            if (cpp) files.Add("sunder_ui.hpp", Tool.Resource("include/sunder_ui.hpp"));
            client.AppendLine(cpp ? "#pragma once\n#include <sunder_ui.hpp>" : "#pragma once\n#include <sunder_ui.h>");
            client.AppendLine(cpp
                ? "sunder::ui::text label(sunder::ui::label);\nbool submit(sunder::ui::client &, sunder::ui::text);"
                : "sunder_ui_text label(sunder_ui_label);\nint submit(sunder_ui_client, sunder_ui_text);");
            foreach (var binding in project.Bindings) CFamily(client, completions, binding, cpp);
            files.Add(cpp ? "bindings.hpp" : "bindings.h", Source(client.ToString()));
            files.Add(project.ViewEntry, Source(Tool.Template("adapter.c.in").Replace("@complete@", completions.ToString())));
        }
    }

    private static void Rust(StringBuilder code, StringBuilder completions, Binding binding)
    {
        var method = binding.Method;
        var request = method.RequestName + (method.BorrowsText ? "<'_>" : "");
        RustRequest(code, method);
        code.AppendLine($"pub fn {method.CodeName}(client: Client, request: {request}) -> bool {{");
        code.AppendLine($"    client.submit({binding.Index}, &[");
        foreach (var (name, value) in method.Signature.Request)
        {
            var kind = value.Type switch
            {
                "string" => "Text", "boolean" => "Boolean", "integer" => "Integer", _ => "Number",
            };
            code.AppendLine($"        Value::{kind}(request.{Identifier.Snake(name)}),");
        }
        code.AppendLine("    ])\n}");
        var output = method.Signature.Result.Type switch
        {
            "string" => "data", "integer" => "number as i64", "boolean" => "number != 0.0", _ => "number",
        };
        completions.AppendLine($"            {binding.Index} => panel::on_{method.CodeName}(call, status.map(|()| {output})),");
    }

    private static void CFamily(StringBuilder code, StringBuilder completions, Binding binding, bool cpp)
    {
        var method = binding.Method;
        var type = CRequest(code, method, cpp, view: true);
        var result = CType(method.Signature.Result, cpp, true);
        var handler = "on_" + method.CodeName;
        code.AppendLine(cpp
            ? $"sunder::ui::text {handler}(sunder::ui::call, sunder::ui::result<{result}>);"
            : $"sunder_ui_text {handler}(sunder_ui_call, sunder_ui_status, {result});");
        code.AppendLine(cpp
            ? $"inline bool {method.CodeName}(sunder::ui::client &client, {type} request) {{"
            : $"static inline int {method.CodeName}(sunder_ui_client client, {type} request) {{");
        code.AppendLine("    const sunder_ui_value fields[] = {");
        foreach (var (name, value) in method.Signature.Request)
        {
            var field = "request." + (cpp ? name : Identifier.Snake(name));
            var kind = value.Type == "boolean" ? "BOOL" : value.Type.ToUpperInvariant();
            var text = value.Type == "string" ? cpp ? field + ".borrow()" : field : "sunder_ui_string(NULL, 0)";
            var number = value.Type == "string" ? "0" : cpp ? $"static_cast<double>({field})" : $"(double){field}";
            code.AppendLine($"        {{ SUNDER_UI_{kind}, {text}, {number} }},");
        }
        code.AppendLine("    };");
        var arguments = $"{binding.Index}, fields, {method.Signature.Request.Count}";
        code.AppendLine(cpp
            ? $"    return client.submit({arguments});\n}}"
            : $"    return sunder_ui_submit(client, {arguments});\n}}");
        var output = method.Signature.Result.Type switch
        {
            "string" => "data", "integer" => "(int64_t)number", "boolean" => "number != 0.0", _ => "number",
        };
        completions.AppendLine(cpp
            ? $"    case {binding.Index}: show({handler}(call, {{ status, {output} }}).borrow()); return;"
            : $"    case {binding.Index}: show({handler}(call, status, {output})); return;");
    }
}
