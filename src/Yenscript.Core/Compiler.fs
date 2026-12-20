namespace Yenscript.Core

/// Embedding facade: returns WAT. The caller supplies package text and invokes WABT.
module Compiler =
    let compile source = WasmCompiler.compile source

    let compileWithPackages packages source =
        WasmCompiler.compileWithPackages packages source

    let compileWithPackagesAndModules packages modules source =
        WasmCompiler.compileWithPackagesAndModules packages modules source

    let compileWithPackageIdentitiesAndModules packages modules identities source =
        WasmCompiler.compileWithPackageIdentitiesAndModules packages modules identities source

module Core =
    let compile source = Compiler.compile source

    let compileWithPackages packages source =
        Compiler.compileWithPackages packages source

    let compileWithPackagesAndModules packages modules source =
        Compiler.compileWithPackagesAndModules packages modules source

    let compileWithPackageIdentitiesAndModules packages modules identities source =
        Compiler.compileWithPackageIdentitiesAndModules packages modules identities source
