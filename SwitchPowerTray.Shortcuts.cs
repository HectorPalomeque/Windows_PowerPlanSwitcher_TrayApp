using System;
using System.Windows.Forms;

public sealed partial class TrayContext
{
    private string DescribeHoldTarget(string label, int index, decimal seconds)
    {
        return index < 1
            ? L("Disabled; normal clicks still work.", "Desactivado; los clics normales siguen funcionando.")
            : string.Format(L("Hold for {0:0.#} s: {1}. Hold again to return.", "Mant\u00e9n {0:0.#} s: {1}. Repite para volver."), seconds, label);
    }

    private bool CommitHoldShortcutSettings(char left, char right, int leftMs, int rightMs, Func<bool> save)
    {
        char previousLeft = _leftHoldSlot, previousRight = _rightHoldSlot;
        int previousLeftMs = _leftHoldMilliseconds, previousRightMs = _rightHoldMilliseconds;
        _leftHoldSlot = left; _rightHoldSlot = right;
        _leftHoldMilliseconds = leftMs; _rightHoldMilliseconds = rightMs;
        bool saved = false;
        try { saved = save(); }
        finally
        {
            if (!saved)
            {
                _leftHoldSlot = previousLeft; _rightHoldSlot = previousRight;
                _leftHoldMilliseconds = previousLeftMs; _rightHoldMilliseconds = previousRightMs;
            }
        }
        if (!saved) return false;
        if (previousLeft != left) _holdShortcutReturns.Remove(MouseButtons.Left);
        if (previousRight != right) _holdShortcutReturns.Remove(MouseButtons.Right);
        return true;
    }

    private void VerifyShortcuts(Action<string,bool> check)
    {
        char previousLeft = _leftHoldSlot, previousRight = _rightHoldSlot;
        int previousLeftMs = _leftHoldMilliseconds, previousRightMs = _rightHoldMilliseconds;
        var tag = new HoldShortcutReturn();
        HoldShortcutReturn existing;
        bool hadExisting = _holdShortcutReturns.TryGetValue(MouseButtons.Left, out existing);
        _holdShortcutReturns[MouseButtons.Left] = tag;
        char newLeft = previousLeft == 'G' ? 'H' : 'G';
        try
        {
            check("Long-click save failure keeps active shortcut and return plan",
                !CommitHoldShortcutSettings(newLeft, previousRight, 4000, 5000, () => false)
                && _leftHoldSlot == previousLeft && _leftHoldMilliseconds == previousLeftMs
                && _rightHoldMilliseconds == previousRightMs && _holdShortcutReturns[MouseButtons.Left] == tag);
            check("Long-click success saves timing and clears only changed return",
                CommitHoldShortcutSettings(newLeft, previousRight, 4000, 5000, () => true)
                && _leftHoldSlot == newLeft && _leftHoldMilliseconds == 4000
                && _rightHoldMilliseconds == 5000 && !_holdShortcutReturns.ContainsKey(MouseButtons.Left));
        }
        finally
        {
            _leftHoldSlot = previousLeft; _rightHoldSlot = previousRight;
            _leftHoldMilliseconds = previousLeftMs; _rightHoldMilliseconds = previousRightMs;
            if (hadExisting) _holdShortcutReturns[MouseButtons.Left] = existing;
            else _holdShortcutReturns.Remove(MouseButtons.Left);
        }
    }
}