using System.Windows;
using System.Windows.Controls;
using LotusOddEven.Core.Models;

namespace LotusOddEven.App.Views;

public partial class CardLearnWindow : Window
{
    public string Fingerprint { get; }
    public string FingerprintDisplay { get; }
    public bool Saved { get; private set; }
    public int SelectedRank { get; private set; } = 1;
    public Suit SelectedSuit { get; private set; } = Suit.Spade;

    public CardLearnWindow(string fingerprint, int? suggestedRank = null, Suit? suggestedSuit = null)
    {
        InitializeComponent();
        Fingerprint = fingerprint;
        FingerprintDisplay = fingerprint.Length <= 24
            ? $"지문: {fingerprint}"
            : $"지문: {fingerprint[..12]}…{fingerprint[^8..]}";
        DataContext = this;

        for (var i = 1; i <= 10; i++)
            RankBox.Items.Add(i.ToString());
        RankBox.SelectedIndex = Math.Clamp((suggestedRank ?? 1) - 1, 0, 9);

        if (suggestedSuit is Suit s)
        {
            SuitBox.SelectedIndex = s switch
            {
                Suit.Spade => 0,
                Suit.Club => 1,
                Suit.Diamond => 2,
                Suit.Heart => 3,
                _ => 0
            };
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SelectedRank = RankBox.SelectedIndex + 1;
        SelectedSuit = SuitBox.SelectedIndex switch
        {
            1 => Suit.Club,
            2 => Suit.Diamond,
            3 => Suit.Heart,
            _ => Suit.Spade
        };
        Saved = true;
        DialogResult = true;
        Close();
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        Saved = false;
        DialogResult = false;
        Close();
    }
}
