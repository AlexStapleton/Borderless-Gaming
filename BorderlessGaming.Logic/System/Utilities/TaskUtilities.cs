using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BorderlessGaming.Logic.System.Utilities
{
    public static class TaskUtilities
    {
        public static async Task WaitAndStartTaskAsync(Action target, int iHowLongToWait)
        {
            var ts = new CancellationTokenSource();
            var ct = ts.Token;
           await Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(iHowLongToWait), ct);
                target();
            }, ct);
        }
    }
}
