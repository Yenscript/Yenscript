namespace Yenscript.Core

open System.Threading

/// Host-configurable frontend limits. Byte budgets are counted in UTF-8 bytes.
type CompileBudgets =
    { MaxSourceBytes: int
      MaxPackageBytes: int
      MaxGenericSpecializations: int
      CancellationToken: CancellationToken }

    static member Default =
        { MaxSourceBytes = 4 * 1024 * 1024
          MaxPackageBytes = 16 * 1024 * 1024
          MaxGenericSpecializations = 512
          CancellationToken = CancellationToken.None }

    member this.WithCancellation(cancellationToken: CancellationToken) =
        { this with
            CancellationToken = cancellationToken }
