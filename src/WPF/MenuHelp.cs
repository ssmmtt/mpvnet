
using System;
using System.Linq;
using System.Windows.Controls;

namespace mpvnet
{
    public class MenuHelp
    {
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
