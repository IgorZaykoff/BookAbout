// Удерживает Windows от перехода в сон во время длительной обработки. Установка занятости повторяема,
// а освобождение возвращает прежнее поведение питания.

using System.Runtime.InteropServices;

namespace BookForm;

// Used on the form's UI thread: Windows execution state belongs to that thread.
// Prevent only automatic system sleep; allow the display to turn off and manual sleep.
internal sealed class ProcessingPower : IDisposable
{
    const uint Continuous=0x80000000, SystemRequired=0x00000001;
    readonly Func<uint,uint> setState;
    bool held;
    internal ProcessingPower(Func<uint,uint>? setState=null)=>this.setState=setState??SetThreadExecutionState;
    internal void SetBusy(bool busy){
        if(busy==held)return;
        if(setState(Continuous|(busy?SystemRequired:0))==0){
            AppLog.Write("processing.power.failed",new{Busy=busy,Error=Marshal.GetLastWin32Error()});return;
        }
        held=busy;
        AppLog.Write("processing.power",new{Held=held});
    }
    public void Dispose()=>SetBusy(false);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern uint SetThreadExecutionState(uint flags);
}
