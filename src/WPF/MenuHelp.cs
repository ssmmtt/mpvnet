
using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace mpvnet
{
    public class MenuHelp
    {
        public static void DisableCloseAnimation(ContextMenu menu)
        {
            if (menu == null)
                return;

            menu.Opened += (sender, args) =>
            {
                if (menu.Parent is Popup popup)
                    popup.PopupAnimation = PopupAnimation.None;
            };
        }

        public static void CloseImmediately(ContextMenu menu)
        {
            if (menu == null)
                return;

            CloseSubmenus(menu);

            if (menu.Parent is Popup popup)
                popup.PopupAnimation = PopupAnimation.None;

            if (menu.IsOpen)
                menu.IsOpen = false;
        }

        static void CloseSubmenus(ItemsControl parent)
        {
            if (parent == null)
                return;

            foreach (object item in parent.Items)
            {
                if (item is MenuItem mi && mi.IsSubmenuOpen)
                {
                    CloseSubmenus(mi);
                    mi.IsSubmenuOpen = false;
                }
            }
        }

        public static MenuItem Add(ItemCollection items, string path)
        {
            string[] a = path.Split(new[] { " > ", " | " }, StringSplitOptions.RemoveEmptyEntries);
            ItemCollection itemCollection = items;

            for (int x = 0; x < a.Length; x++)
            {
                string escapedHeader = a[x].Replace("_", "__");
                bool found = false;

                if (x < a.Length - 1)
                {
                    foreach (MenuItem i in itemCollection.OfType<MenuItem>())
                    {
                        if (i.Header is string h && h == escapedHeader)
                        {
                            found = true;
                            itemCollection = i.Items;
                            break;
                        }
                    }
                }

                if (!found)
                {
                    if (x == a.Length - 1)
                    {
                        if (a[x] == "-")
                            itemCollection.Add(new Separator());
                        else
                        {
                            MenuItem item = new MenuItem() { Header = escapedHeader };
                            itemCollection.Add(item);
                            return item;
                        }
                    }
                    else
                    {
                        MenuItem item = new MenuItem() { Header = escapedHeader };
                        itemCollection.Add(item);
                        itemCollection = item.Items;
                    }
                }
            }
            return null;
        }
    }
}
