namespace Tbt.Carrier

/// Pure accounting decisions the carrier makes about *numbers*, not about sockets,
/// frames or threads, so they live outside the scheduler: a unit test can call them
/// with synthetic inputs and no live session. The module name and the signatures are
/// part of the tests' contract (`Tbt.Carrier.SessionCarrierInternals`), so moving the
/// code here changes only which file it is compiled from.
module SessionCarrierInternals =
    /// Single source for the default minimum-active-paths cap. The CLI alias
    /// (`Tbt.Cli.Common.minActivePathsDefaultCap`) and the carrier fallback both
    /// read this value; there is no second copy of the literal to drift.
    let MinActivePathsCap = 16

    let advanceRepairCredit (previous: int) (renderedRepair: bool) (renderedData: bool) =
        if renderedRepair then 0
        elif renderedData then previous + 1
        else previous
