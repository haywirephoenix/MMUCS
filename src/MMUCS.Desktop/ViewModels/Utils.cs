using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MMUCS.Core;
using MMUCS.Core.Imaging.Upscaling;
using MMUCS.Core.Scumm;

namespace MMUCS.Desktop.ViewModels;

public static class Utils{

    public static T SelectByPriority<T>(
    IReadOnlyList<T> items,
    Func<T, bool> preferredPredicate = null,
    Func<T, bool> fallbackPredicate = null)
    {
        if (items.Count == 0)
            return default;

        T fallbackMatch = default;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (preferredPredicate != null && preferredPredicate(item))
                return item;

            if (fallbackMatch == null && fallbackPredicate != null && fallbackPredicate(item))
                fallbackMatch = item;
        }

        return fallbackMatch ?? items[0];
    }

}