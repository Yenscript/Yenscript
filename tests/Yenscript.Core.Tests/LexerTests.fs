namespace Yenscript.Core.Tests

open FParsec
open Xunit
open Yenscript.Core

module LexerTests =
    [<Fact>]
    let ``structured diagnostic preserves expected token and position`` () =
        match Lexer.runDiagnostic "E999" (Lexer.symbol ";" .>> eof) "x" with
        | Result.Error [ d ] ->
            Assert.Contains("Expected ';'", d.Message)
            Assert.Equal(1, d.Position.Line)
            Assert.Equal(1, d.Position.Column)
        | _ -> failwith "Expected a structured parse diagnostic"

    [<Fact>]
    let ``structured diagnostic preserves explicit error messages`` () =
        match Lexer.runDiagnostic "E999" (fail "custom parser error": Parser<unit, Lexer.ParserState>) "" with
        | Result.Error [ d ] -> Assert.Equal("custom parser error", d.Message)
        | _ -> failwith "Expected an explicit parser diagnostic"

    [<Fact>]
    let ``parse diagnostic omits comment alternatives and names the missing delimiter`` () =
        match Parser.parse "fn main() { const x: int = 1 }" with
        | Result.Error [ diagnostic ] ->
            Assert.Equal("Expected ';'", diagnostic.Message)
            Assert.DoesNotContain("'//'", diagnostic.Message)
            Assert.DoesNotContain("'/*'", diagnostic.Message)
        | _ -> failwith "Expected a syntax diagnostic"

        match Parser.parse "fn main() { if (true { } }" with
        | Result.Error [ diagnostic ] -> Assert.Equal("Expected ')'", diagnostic.Message)
        | _ -> failwith "Expected a syntax diagnostic"

        match Parser.parse "fn main( { }" with
        | Result.Error [ diagnostic ] -> Assert.Equal("Expected ')'", diagnostic.Message)
        | _ -> failwith "Expected a syntax diagnostic"

        match Parser.parse "fn main() { const x: int = ; }" with
        | Result.Error [ diagnostic ] ->
            Assert.DoesNotContain("'//'", diagnostic.Message)
            Assert.DoesNotContain("'/*'", diagnostic.Message)
        | _ -> failwith "Expected a syntax diagnostic"

    [<Theory>]
    [<InlineData("variable")>]
    [<InlineData("returnValue")>]
    [<InlineData("trueValue")>]
    [<InlineData("tableName")>]
    let ``keyword prefix does not consume identifiers`` text =
        let parser =
            (Lexer.keyword "var"
             <|> Lexer.keyword "return"
             <|> Lexer.keyword "true"
             <|> Lexer.keyword "table"
             <|> Lexer.identifier)
            .>> eof

        match Lexer.runDiagnostic "E999" (parser .>> eof) text with
        | Result.Ok value -> Assert.Equal(text, value)
        | Result.Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``escaped backslash and tab retain values`` () =
        match Lexer.runDiagnostic "E999" (Lexer.stringLiteral .>> eof) "\"a\\\\b\\tc\"" with
        | Result.Ok value -> Assert.Equal("a\\b\tc", value)
        | Result.Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``hex and unicode escapes decode to scalar values`` () =
        match Lexer.runDiagnostic "E999" (Lexer.stringLiteral .>> eof) "\"\\x1b\\x41\\u041f\\uD83D\\uDE00\"" with
        | Result.Ok value -> Assert.Equal("\u001bA\u041f\U0001F600", value)
        | Result.Error diagnostics -> failwithf "%A" diagnostics

    [<Theory>]
    [<InlineData("\"bad\\q\"")>]
    [<InlineData("\"unclosed")>]
    [<InlineData("\"line\nbreak\"")>]
    [<InlineData("\"\\x1\"")>]
    [<InlineData("\"\\xGG\"")>]
    [<InlineData("\"\\u123\"")>]
    [<InlineData("\"\\uD800\"")>]
    [<InlineData("\"\\uDC00\"")>]
    [<InlineData("\"\\uD800\\u0041\"")>]
    let ``invalid strings fail`` source =
        match Lexer.runDiagnostic "E999" (Lexer.stringLiteral .>> eof) source with
        | Result.Error _ -> ()
        | Result.Ok _ -> failwith "Expected invalid string"
