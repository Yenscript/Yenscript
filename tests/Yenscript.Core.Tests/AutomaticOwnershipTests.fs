namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

module AutomaticOwnershipTests =
    let private managedPackage =
        """
package aomauto;
version "1.0.0";

native type AomHandle @managed { }

native function newObject(): AomHandle @host "aom" "new_object";
native function setField(object: AomHandle, index: int, value: AomHandle): void @host "aom" "set_field";
native function retain(value: AomHandle): AomHandle @host "aom" "retain";
native function release(value: AomHandle): void @host "aom" "release";
native function adopt(value: AomHandle): AomHandle @host "aom" "adopt";
native function publish(value: AomHandle): AomHandle @host "aom" "publish";
"""

    let private lowerWithManagedPackage source =
        WasmCompiler.lowerWithPackages (Map.ofList [ "aomauto.ysp", managedPackage ]) source
        |> TestHelpers.unwrap

    let private hostCallCounts (moduleFile: WasmModule) =
        let rec flatten instructions =
            instructions
            |> List.collect (fun instruction ->
                instruction
                :: (match instruction with
                    | IfBlock(yes, no)
                    | IfValue(_, yes, no) -> flatten yes @ flatten no
                    | WhileBlock(condition, body) -> flatten condition @ flatten body
                    | ForBlock(condition, body, step) -> flatten condition @ flatten body @ flatten step
                    | NewTable(_, _, elements)
                    | NewManagedTable(_, _, elements) -> elements |> List.collect flatten
                    | NewRecord(_, fields)
                    | NewManagedRecord(_, fields) -> fields |> List.collect (fun (_, code) -> flatten code)
                    | NewRecordTable(_, _, elements)
                    | NewManagedRecordTable(_, _, elements) ->
                        elements
                        |> List.collect (fun fields -> fields |> List.collect (fun (_, code) -> flatten code))
                    | _ -> []))

        moduleFile.Hosts
        |> List.map (fun host -> host.Index, host.Name)
        |> Map.ofList
        |> fun hostNames ->
            moduleFile.Functions
            |> List.collect (fun functionFile -> flatten functionFile.Body)
            |> List.choose (function
                | HostFunctionCall call -> Map.tryFind call.Index hostNames
                | _ -> None)
            |> List.countBy id
            |> Map.ofList

    [<Theory>]
    [<InlineData("@ManualOwnershipManagement; fn main() {}")>]
    [<InlineData("@AutomaticOwnershipManagement; fn main() {}")>]
    [<InlineData("// leading comment\n@ManualOwnershipManagement; fn main() {}")>]
    let ``ownership directive is accepted at the start of a file`` source =
        Assert.True(Parser.parse source |> Result.isOk)

    [<Fact>]
    let ``ownership directive records its mode`` () =
        let manual =
            Parser.parse "@ManualOwnershipManagement; fn main() {}" |> TestHelpers.unwrap

        let automatic =
            Parser.parse "@AutomaticOwnershipManagement; fn main() {}" |> TestHelpers.unwrap

        match manual.Members with
        | OwnershipDirective(ManualOwnership, _) :: _ -> ()
        | _ -> failwith "Expected a manual ownership directive"

        match automatic.Members with
        | OwnershipDirective(AutomaticOwnership, _) :: _ -> ()
        | _ -> failwith "Expected an automatic ownership directive"

    [<Fact>]
    let ``legacy misspelled ownership directives remain accepted`` () =
        let manual =
            Parser.parse "@ManualOwnershipManagment; fn main() {}" |> TestHelpers.unwrap

        let automatic =
            Parser.parse "@AutomaticOwnershipManagment; fn main() {}" |> TestHelpers.unwrap

        match manual.Members, automatic.Members with
        | OwnershipDirective(ManualOwnership, _) :: _, OwnershipDirective(AutomaticOwnership, _) :: _ -> ()
        | _ -> failwith "Expected legacy ownership directives to keep their modes"

    [<Fact>]
    let ``ownership directive after imports is rejected`` () =
        let result =
            Parser.parse "using package \"aomauto.ysp\" as aom; @AutomaticOwnershipManagement; fn main() {}"

        match result with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E020")
        | Ok _ -> failwith "Expected a syntax error"

    [<Fact>]
    let ``ownership directive requires no space after at sign`` () =
        match Parser.parse "@ AutomaticOwnershipManagement; fn main() {}" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E020")
        | Ok _ -> failwith "Expected a syntax error"

    [<Fact>]
    let ``automatic mode inserts retain release adopt and publish calls`` () =
        let source =
            """
@AutomaticOwnershipManagement;
using package "aomauto.ysp" as aom;
from aom import *;

export fn makePair(): AomHandle {
    const root: AomHandle = aom:newObject();
    const child: AomHandle = aom:newObject();
    aom:setField(root, 0, child);
    return root;
}

fn main() {}
"""

        let moduleFile = lowerWithManagedPackage source
        let counts = hostCallCounts moduleFile

        Assert.True(Map.tryFind "adopt" counts |> Option.defaultValue 0 >= 2)
        Assert.True(Map.tryFind "retain" counts |> Option.defaultValue 0 >= 1)
        Assert.True(Map.tryFind "release" counts |> Option.defaultValue 0 >= 2)
        Assert.True(Map.tryFind "publish" counts |> Option.defaultValue 0 >= 1)

    [<Fact>]
    let ``manual mode does not insert ownership calls`` () =
        let source =
            """
using package "aomauto.ysp" as aom;
from aom import *;

export fn makePair(): AomHandle {
    const root: AomHandle = aom:newObject();
    const child: AomHandle = aom:newObject();
    aom:setField(root, 0, child);
    return root;
}

fn main() {}
"""

        let moduleFile = lowerWithManagedPackage source
        let counts = hostCallCounts moduleFile

        Assert.Equal(0, counts |> Map.tryFind "adopt" |> Option.defaultValue 0)
        Assert.Equal(0, counts |> Map.tryFind "retain" |> Option.defaultValue 0)
        Assert.Equal(0, counts |> Map.tryFind "release" |> Option.defaultValue 0)
        Assert.Equal(0, counts |> Map.tryFind "publish" |> Option.defaultValue 0)

    [<Fact>]
    let ``automatic mode allows managed handles in tables`` () =
        let source =
            """
@AutomaticOwnershipManagement;
using package "aomauto.ysp" as aom;
from aom import *;

fn main() {
    const values: table<AomHandle> = {aom:newObject(), aom:newObject()};
}
"""

        let moduleFile = lowerWithManagedPackage source
        let counts = hostCallCounts moduleFile
        Assert.True(Map.tryFind "adopt" counts |> Option.defaultValue 0 >= 2)
        Assert.True(Map.tryFind "release" counts |> Option.defaultValue 0 >= 1)

    [<Fact>]
    let ``automatic mode manages tables and strings without AOM imports`` () =
        let source =
            """
@AutomaticOwnershipManagement;

export fn useTable(): int {
    const values: table<int> = {1, 2, 3};
    const text: string = "hello";
    return values:Get(1) + text.Length;
}

fn main() {}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap
        Assert.True(moduleFile.AutomaticOwnership)
        Assert.DoesNotContain(moduleFile.Hosts, fun host -> host.Module = "aom")
        let wat = WasmEmitter.emit moduleFile
        Assert.Contains("$managed_alloc", wat)
        Assert.Contains("$managed_retain", wat)
        Assert.Contains("$managed_dec", wat)
        Assert.Contains("$managed_free", wat)

    [<Fact>]
    let ``manual mode does not emit managed runtime for tables and strings`` () =
        let source =
            """
export fn useTable(): int {
    const values: table<int> = {1, 2, 3};
    const text: string = "hello";
    return values:Get(1) + text.Length;
}

fn main() {}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap
        Assert.False(moduleFile.AutomaticOwnership)
        let wat = WasmEmitter.emit moduleFile
        Assert.DoesNotContain("$managed_alloc", wat)
        Assert.DoesNotContain("$managed_retain", wat)

    [<Fact>]
    let ``automatic string self-assignment uses the append builtin`` () =
        let source =
            """
@AutomaticOwnershipManagement;
using package system;
from system import *;

fn main() {
    var text: string = "a";
    text += "b";
    text = text + "c";
}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap
        let counts = hostCallCounts moduleFile
        Assert.True(Map.tryFind "concat_append" counts |> Option.defaultValue 0 >= 2)
        let wat = WasmEmitter.emit moduleFile
        Assert.Contains("$builtin_concat_append", wat)

    [<Fact>]
    let ``console read compiles through the runtime bridge`` () =
        let source =
            """
using package system;
from system import *;

fn main() {
    const line: string = console:read();
    console:print(line);
}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap
        Assert.Contains(moduleFile.Hosts, fun host -> host.Module = "env" && host.Name = "console_read")
        let wat = WasmEmitter.emit moduleFile
        Assert.Contains("$builtin_console_read", wat)
        Assert.Contains("$console_read_host", wat)

    [<Fact>]
    let ``console beep compiles to a two-argument host import`` () =
        let source =
            """
using package system;
from system import *;

fn main() {
    console:beep(25, 880);
}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap

        let beep =
            moduleFile.Hosts
            |> List.find (fun host -> host.Module = "env" && host.Name = "console_beep")

        Assert.Equal<ValType list>([ ValType.I32; ValType.I32 ], beep.Signature.Parameters)
        Assert.Empty(beep.Signature.Results)
        Assert.Equal<ValType list>([ ValType.I32; ValType.I32 ], beep.ImportSignature.Parameters)

    [<Fact>]
    let ``console color properties compile through host imports`` () =
        let source =
            """
using package system;
from system import *;

fn main() {
    console.BackgroundColor = console.color.green;
    console.TextColor = console.color.green;
    console.ForegroundColor = console.color.white;
    const background: color = console.BackgroundColor;
    const text: color = console.TextColor;
    if (background == console.color.green) {}
    if (text == console.color.green) {}
}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap
        let hostNames = moduleFile.Hosts |> List.map (fun host -> host.Name)
        Assert.Contains("console_get_background_color", hostNames)
        Assert.Contains("console_set_background_color", hostNames)
        Assert.Contains("console_get_text_color", hostNames)
        Assert.Contains("console_set_text_color", hostNames)

    [<Fact>]
    let ``console resetColor compiles to a host import`` () =
        let source =
            """
using package system;
from system import *;

fn main() {
    console:resetColor();
}
"""

        let moduleFile = WasmCompiler.lower source |> TestHelpers.unwrap
        Assert.Contains(moduleFile.Hosts, fun host -> host.Module = "env" && host.Name = "console_reset_color")

    [<Fact>]
    let ``automatic table Append and Resize lower to managed table helpers`` () =
        let source =
            """
@AutomaticOwnershipManagement;
using package system;
from system import *;

record Item { name: string; count: int; }

fn main() {
    const ints: table<int> = {1};
    ints:Append(2);
    ints:Resize(3);
    const names: table<string> = {"a"};
    names:Append("b");
    names:Resize(2);
    const items: table<Item> = { Item { name: "a", count: 1 } };
    items:Append(Item { name: "b", count: 2 });
    items:Resize(3);
}
"""

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("call $table_grow", wat)
        Assert.Contains("call $table_resize", wat)
        Assert.Contains("call $table_free_payload", wat)

    [<Fact>]
    let ``built-in AOM namespace requires no package import`` () =
        let manual =
            WasmCompiler.lower "fn main() { const value: int = aom:newObject(); }"
            |> TestHelpers.unwrap

        Assert.Contains(manual.Hosts, fun host -> host.Module = "aom" && host.Name = "new_object")

        let automatic =
            WasmCompiler.lower
                """
@AutomaticOwnershipManagement;

export fn make(): AomHandle {
    return aom:newObject();
}

fn main() {}
"""
            |> TestHelpers.unwrap

        Assert.Contains(automatic.Hosts, fun host -> host.Module = "aom" && host.Name = "new_object")

    [<Fact>]
    let ``AOM host imports are omitted when the namespace is unused`` () =
        let moduleFile = WasmCompiler.lower "fn main() {}" |> TestHelpers.unwrap
        Assert.DoesNotContain(moduleFile.Hosts, fun host -> host.Module = "aom")

    [<Fact>]
    let ``AOM rejects cyclic managed record and variant references`` () =
        let expectE028 source =
            match WasmCompiler.compile source with
            | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E028")
            | Ok _ -> failwith "Expected E028 for a cyclic managed reference"

        expectE028
            """
@AutomaticOwnershipManagement;
record Node { next: option<Node>; }
fn main() {}
"""

        expectE028
            """
@AutomaticOwnershipManagement;
variant Tree { Leaf { value: int; }, Branch { children: option<Tree>; } }
fn main() {}
"""

        expectE028
            """
@AutomaticOwnershipManagement;
record Left { right: option<Right>; }
record Right { left: option<Left>; }
fn main() {}
"""

    [<Fact>]
    let ``manual ownership still allows cyclic record references`` () =
        let source =
            """
record Node { next: option<Node>; }
fn main() {}
"""

        WasmCompiler.compile source |> TestHelpers.unwrap |> ignore
