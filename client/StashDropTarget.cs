using System;
using System.Threading.Tasks;
using Comfort.Common;
using Diz.LanguageExtensions;
using EFT;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using UnityEngine;
using UnityEngine.UI;

namespace InRaidMenus.Patches;

/// <summary>
/// Lets the player drop a dragged item onto the bottom bar's 角色 button to put it into the stash.
///
/// The item view's OnEndDrag/ProcessItem looks for the nearest IContainerView under the cursor and
/// calls CanAccept/AcceptItem, exactly like dropping into the stash grid. This component provides the
/// same contract on the button: it finds free space in the stash grid and runs the ordinary
/// ItemManipulator.Move operation, so the result is identical to dropping the item on the grid.
/// </summary>
internal sealed class StashDropTarget : MonoBehaviour, IContainerView
{
    // Same colours the vanilla grid drop target uses (GridView.ValidMoveColor / InvalidOperationColor).
    private static readonly Color ValidMoveColor = new Color(0.06f, 0.38f, 0.06f, 0.57f);
    private static readonly Color InvalidMoveColor = new Color(0.68f, 0f, 0f, 0.57f);

    private Image _image;
    private Color _originalColor;
    private bool _hasOriginalColor;
    private Item _highlightedItem;

    private void Awake()
    {
        _image = GetComponent<Image>();
        if (_image == null)
        {
            _image = GetComponentInChildren<Image>();
        }

        if (_image != null)
        {
            _originalColor = _image.color;
            _hasOriginalColor = true;
        }
    }

    private void EnsureImage()
    {
        if (_image != null)
        {
            return;
        }

        _image = GetComponent<Image>() ?? GetComponentInChildren<Image>();
        if (_image != null && !_hasOriginalColor)
        {
            _originalColor = _image.color;
            _hasOriginalColor = true;
        }
    }

    private static Player GetRaidPlayer()
    {
        try
        {
            return Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
        }
        catch
        {
            return null;
        }
    }

    private static InventoryController GetController()
    {
        var player = GetRaidPlayer();
        return player != null ? player.InventoryController : null;
    }

    private static Stash GetStash()
    {
        var controller = GetController();
        return controller != null && controller.Inventory != null ? controller.Inventory.Stash : null;
    }

    public void HighlightItemViewPosition(DragItemContext itemContext, ItemContext targetItemContext, bool preview)
    {
        if (preview)
        {
            return;
        }

        try
        {
            EnsureImage();
            if (_image == null || !_hasOriginalColor)
            {
                return;
            }

            var item = itemContext != null ? itemContext.Item : null;
            if (item == null)
            {
                _image.color = _originalColor;
                _highlightedItem = null;
                return;
            }

            // Re-evaluate only when the dragged item changes; the check itself is a simulated move.
            if (ReferenceEquals(item, _highlightedItem))
            {
                return;
            }

            _highlightedItem = item;
            var valid = CanAccept(itemContext, targetItemContext, out _);
            _image.color = valid ? ValidMoveColor : InvalidMoveColor;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] stash drop highlight failed: " + e.Message);
        }
    }

    public void DisableHighlight()
    {
        try
        {
            _highlightedItem = null;
            if (_image != null && _hasOriginalColor)
            {
                _image.color = _originalColor;
            }
        }
        catch
        {
            // the button is gone
        }
    }

    public void DragStarted()
    {
    }

    public void DragCancelled()
    {
    }

    public bool CanDrag(ItemContext itemContext)
    {
        return false;
    }

    public bool CanAccept(DragItemContext itemContext, ItemContext targetItemContext, out OperationResult operation)
    {
        operation = default;

        try
        {
            var controller = GetController();
            var stash = GetStash();
            var item = itemContext != null ? itemContext.Item : null;
            if (controller == null || stash == null || stash.Grid == null || item == null)
            {
                return false;
            }

            if (item.Parent != null && item.Parent.Container == stash.Grid)
            {
                return false;
            }

            var address = stash.Grid.FindLocationForItem(item);
            if (address == null)
            {
                operation = new NoFreeSpaceError(item);
                return false;
            }

            operation = ItemManipulator.Move(item, address, controller, simulate: true);
            return operation.Succeeded;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] stash drop check failed: " + e.Message);
            return false;
        }
    }

    public async Task AcceptItem(DragItemContext itemContext, ItemContext targetItemContext)
    {
        try
        {
            var controller = GetController();
            var stash = GetStash();
            var item = itemContext != null ? itemContext.Item : null;
            if (controller == null || stash == null || stash.Grid == null || item == null)
            {
                return;
            }

            var address = stash.Grid.FindLocationForItem(item);
            if (address == null)
            {
                return;
            }

            var operation = ItemManipulator.Move(item, address, controller, simulate: true);
            if (operation.Failed)
            {
                InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] dropping the item on 角色 failed: " + operation.Error);
                return;
            }

            itemContext.DragCancelled();
            await controller.TryRunNetworkTransaction(operation);
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] moved a dragged item into the stash from the 角色 button.");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] dropping an item on the 角色 button failed: " + e);
        }
    }
}
