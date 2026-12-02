namespace SignalTracker.Models;

// Explicit nullable database columns. The same contract is used by both log
// entities and the GetNetworkLog response; no shared EF inheritance hierarchy.
public interface INetworkLogRadioFields
{
    int? dl_cqi { get; set; }
    int? ul_cqi { get; set; }
    int? nr_dl_cqi { get; set; }
    int? nr_ul_cqi { get; set; }
    int? lte_dl_cqi { get; set; }
    int? lte_ul_cqi { get; set; }
    int? dl_mcs { get; set; }
    int? ul_mcs { get; set; }
    int? nr_dl_mcs { get; set; }
    int? nr_ul_mcs { get; set; }
    int? lte_dl_mcs { get; set; }
    int? lte_ul_mcs { get; set; }
    double? dl_bler { get; set; }
    double? ul_bler { get; set; }
    double? nr_dl_bler { get; set; }
    double? nr_ul_bler { get; set; }
    double? nr_dl_bler_init { get; set; }
    double? lte_dl_bler { get; set; }
    double? lte_ul_bler { get; set; }
    double? pusch_tx_dbm { get; set; }
    double? pucch_tx_dbm { get; set; }
    int? dl_rank { get; set; }
    int? ul_rank { get; set; }
    int? nr_dl_rank { get; set; }
    int? nr_ul_rank { get; set; }
    int? lte_dl_rank_max { get; set; }
    int? lte_ul_rank { get; set; }
    string? dl_mod { get; set; }
    string? ul_mod { get; set; }
    string? nr_dl_mod { get; set; }
    string? nr_ul_mod { get; set; }
    string? lte_dl_mod { get; set; }
    string? lte_ul_mod { get; set; }
}

public partial class tbl_network_log : INetworkLogRadioFields
{
        public int? dl_cqi { get; set; }
        public int? ul_cqi { get; set; }
        public int? nr_dl_cqi { get; set; }
        public int? nr_ul_cqi { get; set; }
        public int? lte_dl_cqi { get; set; }
        public int? lte_ul_cqi { get; set; }
        public int? dl_mcs { get; set; }
        public int? ul_mcs { get; set; }
        public int? nr_dl_mcs { get; set; }
        public int? nr_ul_mcs { get; set; }
        public int? lte_dl_mcs { get; set; }
        public int? lte_ul_mcs { get; set; }
        public double? dl_bler { get; set; }
        public double? ul_bler { get; set; }
        public double? nr_dl_bler { get; set; }
        public double? nr_ul_bler { get; set; }
        public double? nr_dl_bler_init { get; set; }
        public double? lte_dl_bler { get; set; }
        public double? lte_ul_bler { get; set; }
        public double? pusch_tx_dbm { get; set; }
        public double? pucch_tx_dbm { get; set; }
        public int? dl_rank { get; set; }
        public int? ul_rank { get; set; }
        public int? nr_dl_rank { get; set; }
        public int? nr_ul_rank { get; set; }
        public int? lte_dl_rank_max { get; set; }
        public int? lte_ul_rank { get; set; }
        public string? dl_mod { get; set; }
        public string? ul_mod { get; set; }
        public string? nr_dl_mod { get; set; }
        public string? nr_ul_mod { get; set; }
        public string? lte_dl_mod { get; set; }
        public string? lte_ul_mod { get; set; }
}

public partial class tbl_network_log_neighbour : INetworkLogRadioFields
{
        public int? dl_cqi { get; set; }
        public int? ul_cqi { get; set; }
        public int? nr_dl_cqi { get; set; }
        public int? nr_ul_cqi { get; set; }
        public int? lte_dl_cqi { get; set; }
        public int? lte_ul_cqi { get; set; }
        public int? dl_mcs { get; set; }
        public int? ul_mcs { get; set; }
        public int? nr_dl_mcs { get; set; }
        public int? nr_ul_mcs { get; set; }
        public int? lte_dl_mcs { get; set; }
        public int? lte_ul_mcs { get; set; }
        public double? dl_bler { get; set; }
        public double? ul_bler { get; set; }
        public double? nr_dl_bler { get; set; }
        public double? nr_ul_bler { get; set; }
        public double? nr_dl_bler_init { get; set; }
        public double? lte_dl_bler { get; set; }
        public double? lte_ul_bler { get; set; }
        public double? pusch_tx_dbm { get; set; }
        public double? pucch_tx_dbm { get; set; }
        public int? dl_rank { get; set; }
        public int? ul_rank { get; set; }
        public int? nr_dl_rank { get; set; }
        public int? nr_ul_rank { get; set; }
        public int? lte_dl_rank_max { get; set; }
        public int? lte_ul_rank { get; set; }
        public string? dl_mod { get; set; }
        public string? ul_mod { get; set; }
        public string? nr_dl_mod { get; set; }
        public string? nr_ul_mod { get; set; }
        public string? lte_dl_mod { get; set; }
        public string? lte_ul_mod { get; set; }
}
